using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace MiddlewareConsole.Core;

public sealed record InstallOptions(string? LocalZipPath = null, bool Repair = false);
public sealed record ProvisionResult(string Version, string Source, bool Verified, bool NeedsRepair, string? Note);

public sealed class ProvisionException(string message, ProvisionResult? partial = null, Exception? inner = null)
    : Exception(message, inner)
{
    public ProvisionResult? Partial { get; } = partial;
}

public static class HashUtil
{
    public static string Sha256File(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var v = (double)bytes;
        var u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.#} {units[u]}";
    }
}

/// <summary>HTTPS 下载：断点续传（Range）、.part 临时文件、镜像回退、取消保留已下载部分。</summary>
public static class Downloader
{
    // 整体超时交给调用方取消；这里只检测“长时间没有新数据”的停滞。
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly HttpClient DirectHttp = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private static HttpClient ClientFor(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback ? DirectHttp : Http;

    public static async Task DownloadAsync(
        IReadOnlyList<string> urls, string partPath, long expectedSize,
        IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        Exception? lastError = null;
        foreach (var url in urls)
        {
            try
            {
                await DownloadFromAsync(url, partPath, expectedSize, progress, ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { lastError = ex; }
        }
        throw new ProvisionException($"下载失败（已尝试 {urls.Count} 个来源）：{lastError?.Message}", inner: lastError);
    }

    private static async Task DownloadFromAsync(string url, string partPath, long expectedSize,
        IProgress<double>? progress, CancellationToken ct)
    {
        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
        using var resp = await ClientFor(url).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0 &&
            (expectedSize <= 0 || existing >= expectedSize))
        {
            progress?.Report(100);
            return;
        }
        if (!resp.IsSuccessStatusCode)
            throw new ProvisionException($"下载源返回 {(int)resp.StatusCode}：{url}");

        var append = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0;
        var total = expectedSize > 0 ? expectedSize : existing + (resp.Content.Headers.ContentLength ?? 0);
        using var input = await resp.Content.ReadAsStreamAsync(ct);
        using var output = new FileStream(partPath, append ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        long written = append ? existing : 0;
        int read;
        var lastReport = DateTime.MinValue;
        while (true)
        {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(StallTimeout);
            try
            {
                read = await input.ReadAsync(buffer, readCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ProvisionException($"下载停滞超过 {StallTimeout.TotalSeconds:0} 秒：{url}");
            }
            if (read <= 0) break;
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            if (total > 0 && DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(200))
            {
                progress?.Report(written * 100d / total);
                lastReport = DateTime.UtcNow;
            }
        }
        await output.FlushAsync(ct);
        progress?.Report(100);
    }
}

/// <summary>
/// 预检 -> 下载 -> SHA256 -> 暂存解压 -> 布局校验 -> 落位 -> 写配置 -> 初始化 -> 冒烟 -> 登记。
/// 失败清理暂存；已落位但冒烟失败标记 NeedsRepair，不删除程序。
/// </summary>
public sealed class Provisioner
{
    private readonly RootContext _root;
    private readonly Catalog _catalog;
    private readonly Supervisor _supervisor;
    private readonly DevLog _log;

    public Provisioner(RootContext root, Catalog catalog, Supervisor supervisor, DevLog log)
    {
        _root = root;
        _catalog = catalog;
        _supervisor = supervisor;
        _log = log;
    }

    public async Task<ProvisionResult> InstallAsync(string id, InstallOptions options,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var entry = _catalog.Find(id) ?? throw new ProvisionException($"清单中没有组件 {id}");
        var descriptor = Descriptors.ById(id) ?? throw new ProvisionException($"未知组件 {id}");

        if (!CrossProcessGate.TryEnterProvision())
            throw new ProvisionException("另一个安装/修复/移除操作正在进行，请稍候");
        try
        {
            if (!CrossProcessGate.TryEnterComponent(id))
                throw new ProvisionException($"{descriptor.Name} 正在由另一个启动/停止/安装操作使用，请稍候");
            try
            {
                // 依赖先行：依赖失败则整体中止，上层组件不登记（RabbitMQ 依赖 Erlang）。
                foreach (var depId in entry.Dependencies)
                {
                    var dep = Descriptors.ById(depId)!;
                    if (!File.Exists(dep.ExePath(_root)))
                    {
                        progress?.Report(new OperationProgress(id, "dependency", $"先安装依赖 {dep.Name}...", -1));
                        try
                        {
                            // 本地安装时在同一目录按清单文件名找依赖包（如 rabbitmq 与 erlang 的 zip 放一起）。
                            string? depLocal = null;
                            if (options.LocalZipPath is not null)
                            {
                                var depEntry = _catalog.Find(depId);
                                var candidate = Path.Combine(Path.GetDirectoryName(options.LocalZipPath)!, depEntry?.FileName ?? "");
                                if (depEntry is not null && File.Exists(candidate)) depLocal = candidate;
                            }
                            await InstallInternalAsync(depId, new InstallOptions(depLocal, Repair: false),
                                progress, ct, acquireComponentGate: true);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (ProvisionException ex)
                        {
                            throw new ProvisionException($"依赖 {dep.Name} 安装失败，{descriptor.Name} 未安装：{ex.Message}", inner: ex);
                        }
                    }
                }

                return await InstallInternalAsync(id, options, progress, ct, acquireComponentGate: false);
            }
            finally
            {
                CrossProcessGate.ExitComponent(id);
            }
        }
        finally
        {
            CrossProcessGate.ExitProvision();
        }
    }

    private async Task<ProvisionResult> InstallInternalAsync(string id, InstallOptions options,
        IProgress<OperationProgress>? progress, CancellationToken ct, bool acquireComponentGate)
    {
        var entry = _catalog.Find(id)!;
        var descriptor = Descriptors.ById(id)!;
        var componentGateHeld = false;
        if (acquireComponentGate)
        {
            if (!CrossProcessGate.TryEnterComponent(id))
                throw new ProvisionException($"{descriptor.Name} 正在由另一个启动/停止/安装操作使用，请稍候");
            componentGateHeld = true;
        }
        try
        {
            if (_supervisor.SnapshotOf(id).Runtime == RuntimeState.Running)
                throw new ProvisionException($"{descriptor.Name} 正在运行，请先停止后再安装/修复");

            Report(progress, id, "preflight", "正在预检（磁盘空间、可写性、下载源）...", -1);
            await PreflightAsync(entry, descriptor, options, ct);

            var zipPath = await AcquireZipAsync(entry, options, progress, ct);
            var source = options.LocalZipPath is not null ? "local" : "download";

            Report(progress, id, "extract", "正在解压到暂存目录...", -1);
            var stagingDir = Path.Combine(_root.StagingDir, $"{id}-{Guid.NewGuid():N}");
            string? backupDir = null;
            string? targetDir = null;
            try
            {
                Directory.CreateDirectory(stagingDir);
                ExtractZipSafely(zipPath, stagingDir, entry.StripTopFolder, ct);
                var innerExe = ExpectedInnerExe(entry);
                if (!File.Exists(Path.Combine(stagingDir, innerExe)))
                {
                    throw new ProvisionException($"解压后缺少预期程序 {entry.ExpectedExeRel}，压缩包结构与清单不符");
                }

                targetDir = descriptor.DirPath(_root);
                if (options.Repair && Directory.Exists(targetDir))
                {
                    backupDir = Path.Combine(_root.StagingDir, $"{id}-backup-{Guid.NewGuid():N}");
                    Directory.Move(targetDir, backupDir);
                    // 修复保留用户配置：把旧目录里的配置文件覆盖回新解压内容，其余程序文件用新的。
                    foreach (var rel in ConfigRelPaths(descriptor))
                    {
                        var inner = InnerRel(descriptor, rel);
                        var src = Path.Combine(backupDir, inner);
                        if (!File.Exists(src)) continue;
                        var dst = Path.Combine(stagingDir, inner);
                        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                        File.Copy(src, dst, overwrite: true);
                        // 只有 JVM options 不能接受 BOM；外部编辑器（如记事本）可能加上。
                        if (dst.EndsWith(".options", StringComparison.OrdinalIgnoreCase)) StripUtf8Bom(dst);
                    }
                }

                Directory.Move(stagingDir, targetDir);

                // 安装后动作（白名单）。
                foreach (var action in entry.PostInstallActions)
                {
                    switch (action)
                    {
                        case "writeConfig":
                            Report(progress, id, "writeConfig", "正在生成配置...", -1);
                            // 全新安装覆盖压缩包自带配置；修复时保留已恢复的用户配置，只补缺失文件。
                            Templates.WriteAll(descriptor, _root, overwrite: !options.Repair);
                            break;
                        case "initMysql":
                            Report(progress, id, "initMysql", "正在初始化 MySQL 数据目录并创建 test 库...", -1);
                            await InitMysqlAsync(progress, ct);
                            break;
                        case "createTestDb":
                            // 已并入 initMysql。
                            break;
                        case "smokeTest":
                            Report(progress, id, "smokeTest", "正在启动验证组件可用性...", -1);
                            try
                            {
                                await _supervisor.StartHeldAsync(id, null, ct);
                                await _supervisor.StopHeldAsync(id, null, ct);
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                var result = new ProvisionResult(entry.Version, source, Verified: false, NeedsRepair: true,
                                    $"已落位但冒烟验证失败：{ex.Message}。日志：{descriptor.MainLogPath(_root)}");
                                _log.Warn($"安装冒烟失败 {descriptor.Name}：{ex.Message}");
                                throw new ProvisionException(result.Note!, result, ex);
                            }
                            break;
                    }
                }

                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    TryDeleteDir(backupDir);
                    backupDir = null;
                }
                var ok = new ProvisionResult(entry.Version, source, Verified: true, NeedsRepair: false, null);
                _log.Info($"{descriptor.Name} {entry.Version} 安装完成（来源 {source}）");
                return ok;
            }
            catch (Exception ex)
            {
                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    try
                    {
                        // 如果冒烟阶段留下运行中的进程，先尽力停掉再回滚目录。
                        try { await _supervisor.StopHeldAsync(id, null, CancellationToken.None); } catch { }
                        if (targetDir is not null && Directory.Exists(targetDir))
                            Directory.Delete(targetDir, recursive: true);
                        Directory.Move(backupDir, targetDir!);
                        backupDir = null;
                    }
                    catch (Exception rollbackEx)
                    {
                        throw new ProvisionException(
                            $"修复失败且回滚失败：{ex.Message}；回滚错误：{rollbackEx.Message}。原目录备份保留在 {backupDir}",
                            inner: ex);
                    }

                    if (ex is OperationCanceledException oce)
                        throw new OperationCanceledException($"修复已取消，已恢复原安装：{oce.Message}", oce, ct);
                    var originalMessage = ex is ProvisionException pe ? pe.Message : ex.Message;
                    throw new ProvisionException($"修复失败，已恢复原安装：{originalMessage}", inner: ex);
                }
                throw;
            }
            finally
            {
                if (Directory.Exists(stagingDir)) TryDeleteDir(stagingDir);
            }
        }
        finally
        {
            if (componentGateHeld) CrossProcessGate.ExitComponent(id);
        }
    }

    /// <summary>组件的用户配置（相对根目录），修复时需原样保留。</summary>
    private static string[] ConfigRelPaths(ComponentDescriptor d) => d.Id switch
    {
        "mysql" => ["mysql/my.ini"],
        "redis" => ["redis/db.conf"],
        "es" => ["elasticsearch/config/elasticsearch.yml", "elasticsearch/config/jvm.options.d/heap.options"],
        "rabbitmq" => ["rabbitmq/rabbitmq.conf", "rabbitmq/enabled_plugins", "rabbitmq/rabbitmq-env-conf.bat"],
        _ => [],
    };

    /// <summary>把根相对路径转成组件目录内的相对路径（去掉首段组件目录名）。</summary>
    private static string InnerRel(ComponentDescriptor d, string rootRel)
    {
        var norm = rootRel.Replace('\\', '/');
        var prefix = d.DirName + "/";
        return (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? norm[prefix.Length..] : norm)
            .Replace('/', Path.DirectorySeparatorChar);
    }

    private static void StripUtf8Bom(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                File.WriteAllBytes(path, bytes[3..]);
        }
        catch { /* 规范化失败不阻断安装 */ }
    }

    private static string ExpectedInnerExe(CatalogEntry entry)
    {
        var rel = entry.ExpectedExeRel.Replace('\\', '/');
        var slash = rel.IndexOf('/');
        return slash >= 0 ? rel[(slash + 1)..].Replace('/', Path.DirectorySeparatorChar) : rel;
    }

    private async Task<string> AcquireZipAsync(CatalogEntry entry, InstallOptions options,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        if (options.LocalZipPath is not null)
        {
            var local = options.LocalZipPath;
            if (!File.Exists(local)) throw new ProvisionException($"本地压缩包不存在：{local}");
            Report(progress, entry.Id, "verify", "正在校验本地压缩包...", -1);
            var hash = await Task.Run(() => HashUtil.Sha256File(local), ct);
            if (!string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ProvisionException($"本地压缩包校验失败（SHA256 不一致），已拒绝安装：{local}");
            return local;
        }

        Directory.CreateDirectory(_root.DownloadsDir);
        var finalPath = Path.Combine(_root.DownloadsDir, entry.FileName);
        if (File.Exists(finalPath))
        {
            var hash = await Task.Run(() => HashUtil.Sha256File(finalPath), ct);
            if (string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                Report(progress, entry.Id, "download", "本地缓存的安装包校验通过，跳过下载", 100);
                return finalPath;
            }
            _log.Warn($"缓存包校验不通过，重新下载：{entry.FileName}");
            File.Delete(finalPath);
        }

        var partPath = finalPath + ".part";
        var dlProgress = new Progress<double>(p =>
            Report(progress, entry.Id, "download", $"正在下载 {entry.FileName}...", p));
        Report(progress, entry.Id, "download", $"正在下载 {entry.FileName}...", -1);
        await Downloader.DownloadAsync(entry.Urls, partPath, entry.SizeBytes, dlProgress, ct);

        Report(progress, entry.Id, "verify", "正在校验下载包完整性...", -1);
        var downloadedHash = await Task.Run(() => HashUtil.Sha256File(partPath), ct);
        if (!string.Equals(downloadedHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteFile(partPath);
            throw new ProvisionException($"下载包 SHA256 校验失败，已删除文件并中止安装：{entry.FileName}");
        }
        File.Move(partPath, finalPath, true);
        return finalPath;
    }

    private async Task PreflightAsync(CatalogEntry entry, ComponentDescriptor descriptor,
        InstallOptions options, CancellationToken ct)
    {
        var problems = new List<string>();

        // 根目录可写
        try
        {
            var probe = Path.Combine(_root.RootPath, ".preflight-write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch { problems.Add("根目录不可写，请把程序放到普通用户可写的目录（不要放系统目录）"); }

        // 磁盘空间
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_root.RootPath)!);
            var need = Math.Max(entry.EstimatedDiskBytes, options.LocalZipPath is { } lp && File.Exists(lp) ? new FileInfo(lp).Length * 2 : 0);
            if (drive.AvailableFreeSpace < need)
                problems.Add($"磁盘空间不足：需要约 {HashUtil.FormatBytes(need)}，可用 {HashUtil.FormatBytes(drive.AvailableFreeSpace)}");
        }
        catch { /* 盘符信息不可用不阻断 */ }

        // 目标已存在且非修复
        if (!options.Repair && File.Exists(descriptor.ExePath(_root)))
            problems.Add($"{descriptor.Name} 已安装在 {descriptor.DirPath(_root)}；请先接管现有安装，或选择修复/重装");

        // 下载源可达（本地包跳过；_downloads 中已有校验通过的缓存包时也无需联网）
        if (options.LocalZipPath is null)
        {
            var cached = Path.Combine(_root.DownloadsDir, entry.FileName);
            var hasValidCache = false;
            if (File.Exists(cached))
            {
                try
                {
                    var cachedHash = await Task.Run(() => HashUtil.Sha256File(cached), ct);
                    hasValidCache = string.Equals(cachedHash, entry.Sha256, StringComparison.OrdinalIgnoreCase);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* 缓存不可读则按需重新下载 */ }
            }
            if (!hasValidCache)
            {
                var reachable = false;
                foreach (var url in entry.Urls)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(TimeSpan.FromSeconds(15));
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                        using var resp = await DownloaderHeadAsync(req, cts.Token);
                        if ((int)resp.StatusCode < 500) { reachable = true; break; }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { /* 尝试下一个来源 */ }
                }
                if (!reachable) problems.Add("下载源不可达，请检查网络，或改用本地压缩包安装");
            }
        }

        if (problems.Count > 0)
            throw new ProvisionException("安装预检未通过：" + string.Join("；", problems));
    }

    private static readonly HttpClient HeadHttp = new();
    private static async Task<HttpResponseMessage> DownloaderHeadAsync(HttpRequestMessage req, CancellationToken ct)
        => await HeadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

    /// <summary>安全解压：拒绝绝对路径与 .. 条目（防 zip-slip），按需剥离顶层目录。</summary>
    public static void ExtractZipSafely(string zipPath, string destDir, string? stripTopFolder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destDir);
        var destFull = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var rel = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrEmpty(rel) || rel.EndsWith('/')) continue;
            if (rel.StartsWith('/') || rel.Contains(':')) continue; // 绝对路径/盘符条目跳过
            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (stripTopFolder is not null && parts.Length > 0 &&
                string.Equals(parts[0], stripTopFolder, StringComparison.OrdinalIgnoreCase))
                parts = parts[1..];
            if (parts.Length == 0 || parts.Any(p => p == ".." || p == ".")) continue;
            var target = Path.GetFullPath(Path.Combine(destDir, string.Join(Path.DirectorySeparatorChar.ToString(), parts)));
            if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
                throw new ProvisionException($"压缩包包含不安全路径条目：{entry.FullName}");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private async Task InitMysqlAsync(IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var d = Descriptors.ById("mysql")!;
        var dataDir = d.DataPath(_root);
        Directory.CreateDirectory(dataDir);
        var existing = Directory.EnumerateFileSystemEntries(dataDir, "*", SearchOption.AllDirectories).Any();
        if (existing)
        {
            _log.Info("MySQL 数据目录已非空，跳过初始化");
            return;
        }

        // 端口取自刚生成的配置并校验有效，且启动临时实例前必须空闲。
        var cfg = new ConfigStore(_root);
        cfg.Reload();
        if (cfg.GetPort("mysql") is not int port)
        {
            var err = cfg.ErrorsForComponent(d).Select(kv => kv.Value).FirstOrDefault() ?? "端口配置缺失或无效";
            throw new ProvisionException($"MySQL 配置错误，无法初始化：{err}");
        }
        if (TcpTable.PortOwner(port) is int occupiedBy)
            throw new ProvisionException($"MySQL 初始化失败：端口 {port} 已被其他进程占用（PID {occupiedBy}），请先停止占用进程或修改端口后重试");

        Directory.CreateDirectory(_root.ToolLogDir);
        var initLog = Path.Combine(_root.ToolLogDir, "mysql-init.log");
        var defaultsFile = Path.Combine(d.DirPath(_root), "my.ini");
        var mysqldExe = d.ExePath(_root);
        var (initCode, initOut) = await Proc.RunAsync(
            Proc.Hidden(mysqldExe, [$"--defaults-file={defaultsFile}", "--initialize-insecure", "--console"], d.DirPath(_root)),
            180000, ct);
        await File.WriteAllTextAsync(initLog, initOut, CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (initCode != 0)
            throw new ProvisionException($"MySQL 初始化失败，详见 {initLog}：{initOut[^Math.Min(500, initOut.Length)..]}");

        // 起一次空密码实例 -> 设置 root/root、建 test 库 -> 优雅关闭。
        // 期间必须确认端口属于我们刚启动的临时实例（MySQL Windows 版可能是父/子两个
        // mysqld 进程，监听者可能是子进程），绝不能误发 SQL 到别的 MySQL。
        int? launchedPid = null;
        try
        {
            var launchStartUtc = DateTime.UtcNow;
            launchedPid = Proc.StartDetached(mysqldExe, [$"--defaults-file={defaultsFile}"], d.DirPath(_root));
            var adminExe = Path.Combine(d.DirPath(_root), "bin", "mysqladmin.exe");
            var deadline = DateTime.UtcNow.AddSeconds(60);
            var ready = false;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var (code, _) = await Proc.RunAsync(Proc.Hidden(adminExe,
                    ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "ping"]), 10000, ct);
                ct.ThrowIfCancellationRequested();
                if (code == 0)
                {
                    var owner = TcpTable.PortOwner(port);
                    if (owner is not int ownerPid ||
                        !IsMysqlLaunchOwner(d, ownerPid, launchedPid.Value, launchStartUtc))
                        throw new ProvisionException(
                            $"MySQL 初始化中止：端口 {port} 当前归属 PID {owner?.ToString() ?? "未知"}，不是刚启动的临时实例（PID {launchedPid}）");
                    ready = true;
                    break;
                }
                await Task.Delay(1000, ct);
            }
            if (!ready) throw new ProvisionException("MySQL 初始化后实例未就绪，请查看日志：" + d.MainLogPath(_root));

            var initPid = TcpTable.PortOwner(port);
            if (initPid is not int ownedPid ||
                !IsMysqlLaunchOwner(d, ownedPid, launchedPid.Value, launchStartUtc))
                throw new ProvisionException($"MySQL 初始化中止：端口 {port} 不是由临时实例（PID {launchedPid}）监听");

            await Task.Delay(1000, ct);
            var clientExe = Path.Combine(d.DirPath(_root), "bin", "mysql.exe");
            var (altersCode, alterOut) = await Proc.RunAsync(Proc.Hidden(clientExe,
                ["-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "--skip-password", "-e",
                 "ALTER USER 'root'@'localhost' IDENTIFIED BY 'root'; CREATE DATABASE IF NOT EXISTS test CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;"],
                d.DirPath(_root)), 60000, ct);
            ct.ThrowIfCancellationRequested();
            if (altersCode != 0) throw new ProvisionException($"MySQL 设置 root 密码/创建 test 库失败：{alterOut}");

            await Proc.RunAsync(Proc.Hidden(adminExe,
                ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "-proot", "shutdown"]), 30000, ct);
            ct.ThrowIfCancellationRequested();
            var stopDeadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < stopDeadline && TcpTable.PortOwner(port) is not null)
                await Task.Delay(500, ct);
            // 等初始化实例（父/子进程）彻底退出，避免冒烟启动的新实例拿不到 ibdata1 的写权限。
            var exitDeadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < exitDeadline &&
                   (IsProcessAlive(launchedPid.Value) || FindOwnedMysqlPids(d).Count > 0))
                await Task.Delay(300, ct);
            if (IsProcessAlive(launchedPid.Value) || FindOwnedMysqlPids(d).Count > 0)
                throw new ProvisionException("MySQL 初始化实例未能在关闭后退出，已取消后续启动");
            Report(progress, "mysql", "initMysql", "MySQL 初始化完成", 100);
        }
        finally
        {
            if (launchedPid is int pid)
                await EnsureMysqlInitStoppedAsync(d, pid);
        }
    }

    private bool IsMysqlLaunchOwner(ComponentDescriptor d, int ownerPid, int launchedPid, DateTime launchStartUtc)
    {
        if (ownerPid == launchedPid) return true;
        // MySQL Windows 版存在父/子 mysqld：监听者可能是刚启动进程的子进程
        // （同一根目录下的 mysqld.exe，且启动时间不早于本次启动）。
        var path = ProcessPathOf(ownerPid);
        if (path is null || !Supervisor.IsOurProcess(d, _root, path, null, false)) return false;
        try
        {
            using var p = Process.GetProcessById(ownerPid);
            return p.StartTime.ToUniversalTime() >= launchStartUtc.AddSeconds(-2);
        }
        catch { return false; }
    }

    private List<int> FindOwnedMysqlPids(ComponentDescriptor d)
    {
        var result = new List<int>();
        foreach (var name in d.ProcessNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (Supervisor.IsOurProcess(d, _root, path, p.ProcessName, false))
                        result.Add(p.Id);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        return result;
    }

    private static string? ProcessPathOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.MainModule?.FileName;
        }
        catch { return null; }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    private async Task EnsureMysqlInitStoppedAsync(ComponentDescriptor d, int pid)
    {
        var pids = new HashSet<int>();
        if (IsProcessAlive(pid))
        {
            var path = ProcessPathOf(pid);
            if (path is null || Supervisor.IsOurProcess(d, _root, path, null, false))
                pids.Add(pid);
        }
        // 父进程可能已退出而子 mysqld 仍在；清理所有本根目录下的 mysqld 残留进程。
        foreach (var owned in FindOwnedMysqlPids(d)) pids.Add(owned);
        if (pids.Count == 0) return;

        foreach (var target in pids)
        {
            if (!IsProcessAlive(target)) continue;
            try
            {
                await Proc.RunAsync(Proc.Hidden(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    ["/PID", target.ToString(), "/T", "/F"]), 30000, CancellationToken.None);
            }
            catch { }
        }
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline &&
               (pids.Any(IsProcessAlive) || FindOwnedMysqlPids(d).Count > 0))
            await Task.Delay(200, CancellationToken.None);
        _log.Warn($"MySQL 初始化临时实例已清理（PID {string.Join(",", pids)}）");
    }

    public async Task RemoveAsync(string id, bool deleteData, bool deleteLogs, CancellationToken ct = default)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        if (!CrossProcessGate.TryEnterProvision())
            throw new ProvisionException("另一个安装/修复/移除操作正在进行，请稍候");
        try
        {
            if (!CrossProcessGate.TryEnterComponent(id))
                throw new ProvisionException($"{d.Name} 正在由另一个启动/停止/安装操作使用，请稍候");
            try
            {
                ct.ThrowIfCancellationRequested();
                // 停止失败/取消必须中止移除，绝不能吞掉异常后继续删程序目录。
                await _supervisor.StopHeldAsync(id, null, ct);
                ct.ThrowIfCancellationRequested();

                var dir = d.DirPath(_root);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
                // Erlang 的 DataRel 与 RabbitMQ 共用，单独移除 Erlang 时不删 RabbitMQ 数据。
                if (deleteData && id != "erlang" && Directory.Exists(d.DataPath(_root)))
                    Directory.Delete(d.DataPath(_root), recursive: true);
                if (deleteLogs)
                {
                    if (d.LogDirRel is not null)
                    {
                        var ld = Path.Combine(_root.RootPath, d.LogDirRel.Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(ld)) Directory.Delete(ld, recursive: true);
                    }
                    else if (File.Exists(d.MainLogPath(_root))) File.Delete(d.MainLogPath(_root));
                }
                _log.Info($"已移除 {d.Name}（deleteData={deleteData}, deleteLogs={deleteLogs}）");
            }
            finally
            {
                CrossProcessGate.ExitComponent(id);
            }
        }
        finally
        {
            CrossProcessGate.ExitProvision();
        }
    }

    private static void Report(IProgress<OperationProgress>? progress, string id, string stage, string message, double percent)
        => progress?.Report(new OperationProgress(id, stage, message, percent));

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void TryDeleteFile(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }
}
