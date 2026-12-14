using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace DBDevCenter.Core;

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
                    await InstallInternalAsync(depId, new InstallOptions(depLocal, Repair: false), progress, ct);
                }
                catch (ProvisionException ex)
                {
                    throw new ProvisionException($"依赖 {dep.Name} 安装失败，{descriptor.Name} 未安装：{ex.Message}", inner: ex);
                }
            }
        }

        return await InstallInternalAsync(id, options, progress, ct);
    }

    private async Task<ProvisionResult> InstallInternalAsync(string id, InstallOptions options,
        IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var entry = _catalog.Find(id)!;
        var descriptor = Descriptors.ById(id)!;
        Report(progress, id, "preflight", "正在预检（磁盘空间、可写性、下载源）...", -1);
        await PreflightAsync(entry, descriptor, options, ct);

        var zipPath = await AcquireZipAsync(entry, options, progress, ct);
        var source = options.LocalZipPath is not null ? "local" : "download";

        Report(progress, id, "extract", "正在解压到暂存目录...", -1);
        var stagingDir = Path.Combine(_root.StagingDir, $"{id}-{Guid.NewGuid():N}");
        string? backupDir = null;
        try
        {
            Directory.CreateDirectory(stagingDir);
            ExtractZipSafely(zipPath, stagingDir, entry.StripTopFolder, ct);
            var innerExe = ExpectedInnerExe(entry);
            if (!File.Exists(Path.Combine(stagingDir, innerExe)))
            {
                throw new ProvisionException($"解压后缺少预期程序 {entry.ExpectedExeRel}，压缩包结构与清单不符");
            }

            var targetDir = descriptor.DirPath(_root);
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

            try
            {
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                    Directory.Move(backupDir, targetDir);
                throw;
            }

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
                            await _supervisor.StartAsync(id, null, ct);
                            await _supervisor.StopAsync(id, null, ct);
                        }
                        catch (Exception ex)
                        {
                            var result = new ProvisionResult(entry.Version, source, Verified: false, NeedsRepair: true,
                                $"已落位但冒烟验证失败：{ex.Message}。日志：{descriptor.MainLogPath(_root)}");
                            _log.Warn($"安装冒烟失败 {descriptor.Name}：{ex.Message}");
                            throw new ProvisionException(result.Note, result, ex);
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
        finally
        {
            if (Directory.Exists(stagingDir)) TryDeleteDir(stagingDir);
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

        // 下载源可达（本地包跳过）
        if (options.LocalZipPath is null)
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
        Directory.CreateDirectory(Path.Combine(_root.LogsDir, "devcenter"));
        var initLog = Path.Combine(_root.LogsDir, "devcenter", "mysql-init.log");
        var defaultsFile = Path.Combine(d.DirPath(_root), "my.ini");
        var (initCode, initOut) = await Proc.RunAsync(
            Proc.Hidden(d.ExePath(_root), [$"--defaults-file={defaultsFile}", "--initialize-insecure", "--console"], d.DirPath(_root)),
            180000, ct);
        await File.WriteAllTextAsync(initLog, initOut, ct);
        if (initCode != 0) throw new ProvisionException($"MySQL 初始化失败，详见 {initLog}：{initOut[^Math.Min(500, initOut.Length)..]}");

        // 起一次空密码实例 -> 设置 root/root、建 test 库 -> 优雅关闭
        Proc.StartDetached(d.ExePath(_root), [$"--defaults-file={defaultsFile}"], d.DirPath(_root));
        ConfigStore? cfg = null;
        try
        {
            cfg = new ConfigStore(_root);
            cfg.Reload();
        }
        catch { }
        var port = cfg?.GetPort("mysql") ?? 3306;
        var adminExe = Path.Combine(d.DirPath(_root), "bin", "mysqladmin.exe");
        var deadline = DateTime.UtcNow.AddSeconds(60);
        var ready = false;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var (code, _) = await Proc.RunAsync(Proc.Hidden(adminExe,
                ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "ping"]), 10000, ct);
            if (code == 0) { ready = true; break; }
            await Task.Delay(1000, ct);
        }
        if (!ready) throw new ProvisionException("MySQL 初始化后实例未就绪，请查看日志：" + d.MainLogPath(_root));
        var initPid = TcpTable.PortOwner(port);

        await Task.Delay(1000, ct);
        var clientExe = Path.Combine(d.DirPath(_root), "bin", "mysql.exe");
        var ( altersCode, alterOut) = await Proc.RunAsync(Proc.Hidden(clientExe,
            ["-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "--skip-password", "-e",
             "ALTER USER 'root'@'localhost' IDENTIFIED BY 'root'; CREATE DATABASE IF NOT EXISTS test CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;"],
            d.DirPath(_root)), 60000, ct);
        if (altersCode != 0) throw new ProvisionException($"MySQL 设置 root 密码/创建 test 库失败：{alterOut}");

        await Proc.RunAsync(Proc.Hidden(adminExe,
            ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "-proot", "shutdown"]), 30000, ct);
        var stopDeadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < stopDeadline && TcpTable.PortOwner(port) is not null)
            await Task.Delay(500, ct);
        // 等初始化实例彻底退出，避免冒烟启动的新实例拿不到 ibdata1 的写权限。
        if (initPid is not null)
        {
            var exitDeadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < exitDeadline)
            {
                try { using var p = System.Diagnostics.Process.GetProcessById(initPid.Value); if (p.HasExited) break; }
                catch (ArgumentException) { break; }
                catch { break; }
                await Task.Delay(300, ct);
            }
        }
        Report(progress, "mysql", "initMysql", "MySQL 初始化完成", 100);
    }

    public async Task RemoveAsync(string id, bool deleteData, bool deleteLogs, CancellationToken ct = default)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        try { await _supervisor.StopAsync(id, null, ct); } catch { /* 未运行/冲突时不阻断移除程序文件 */ }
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
