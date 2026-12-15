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
    /// <summary>停滞/响应头超时（测试可注入短值）。</summary>
    internal static TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    internal static HttpClient ClientFor(string url) =>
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
        // 只对“等响应头”阶段加超时（正文阶段由每读停滞检测管）：接受连接后不发头会无限挂起。
        HttpResponseMessage resp;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerCts.CancelAfter(StallTimeout);
            try
            {
                resp = await ClientFor(url).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ProvisionException($"下载源响应超时（{StallTimeout.TotalSeconds:0} 秒内未收到响应头）：{url}");
            }
        }
        using var respScope = resp;
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0 &&
            (expectedSize <= 0 || existing >= expectedSize))
        {
            progress?.Report(100);
            return;
        }
        if (!resp.IsSuccessStatusCode)
            throw new ProvisionException($"下载源返回 {(int)resp.StatusCode}：{url}");

        // 续传必须核对 Content-Range 起点 == 本地已有长度：镜像回错偏移时追加会毁掉 .part 且白白丢进度。
        var contentRange = resp.Content.Headers.ContentRange;
        var append = resp.StatusCode == HttpStatusCode.PartialContent && existing > 0 &&
                     contentRange?.From == existing;
        long total;
        if (append && contentRange?.Length is long rangeTotal && rangeTotal > 0)
            total = rangeTotal;
        else if (expectedSize > 0)
            total = expectedSize;
        else
            total = (append ? existing : 0) + (resp.Content.Headers.ContentLength ?? 0);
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
        if (total > 0 && written != total)
        {
            // 干净断流（没读满/Content-Length 不符）：报准确原因并保留 .part 供续传，不删进度。
            throw new ProvisionException(
                $"下载不完整（已下载 {HashUtil.FormatBytes(written)}，期望 {HashUtil.FormatBytes(total)}）：{url}，已保留断点续传文件可重试");
        }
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
    private readonly Func<bool>? _isReadOnly;
    private readonly Func<(JavaRuntimeInfo? Info, string? Error)> _javaResolve;

    public Provisioner(RootContext root, Catalog catalog, Supervisor supervisor, DevLog log,
        Func<bool>? isReadOnly = null,
        Func<(JavaRuntimeInfo? Info, string? Error)>? javaResolver = null)
    {
        _root = root;
        _catalog = catalog;
        _supervisor = supervisor;
        _log = log;
        _isReadOnly = isReadOnly;
        _javaResolve = javaResolver ?? (() => JavaRuntime.Resolve());
    }

    /// <summary>只读门：与 Supervisor 同一回调约定，安装/移除入口（下载与解压之前）统一拦截。</summary>
    private void ThrowIfReadOnly(string action)
    {
        if (_isReadOnly?.Invoke() == true)
            throw new ProvisionException($"当前为只读模式（路径待修复或状态文件版本过高），不能{action}");
    }

    public Task<ProvisionResult> InstallAsync(string id, InstallOptions options,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        ThrowIfReadOnly("安装/修复组件");
        return InstallCoreAsync(id, options, progress, ct,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), outermost: true);
    }

    /// <summary>依赖判定：exe 存在且版本探测成功才算已满足（残缺的依赖目录不能冒充已安装）。</summary>
    private bool DependencyPresent(ComponentDescriptor dep) =>
        File.Exists(dep.ExePath(_root)) && VersionProbe.Probe(dep, _root) is not null;

    private async Task<ProvisionResult> InstallCoreAsync(string id, InstallOptions options,
        IProgress<OperationProgress>? progress, CancellationToken ct, HashSet<string> visited, bool outermost)
    {
        var entry = _catalog.Find(id) ?? throw new ProvisionException($"清单中没有组件 {id}");
        var descriptor = Descriptors.ById(id) ?? throw new ProvisionException($"未知组件 {id}");
        if (!visited.Add(id))
        {
            // 传递依赖已处理过（含依赖环回边）：依赖路径只保证存在，返回占位成功由上层继续。
            return new ProvisionResult(entry.Version, "dependency", Verified: true, NeedsRepair: false, null);
        }

        var provisionGateHeld = false;
        var componentGateHeld = false;
        try
        {
            if (outermost)
            {
                if (!CrossProcessGate.TryEnterProvision(_root.RootPath))
                    throw new ProvisionException("另一个安装/修复/移除操作正在进行，请稍候");
                provisionGateHeld = true;
            }
            if (!CrossProcessGate.TryEnterComponent(_root.RootPath, id))
                throw new ProvisionException($"{descriptor.Name} 正在由另一个启动/停止/安装操作使用，请稍候");
            componentGateHeld = true;
            try
            {
                // 依赖先行（含传递依赖，visited 去重）：依赖失败则整体中止，上层组件不登记（RabbitMQ 依赖 Erlang）。
                foreach (var depId in entry.Dependencies)
                {
                    var dep = Descriptors.ById(depId)!;
                    if (DependencyPresent(dep))
                    {
                        visited.Add(depId);
                        continue;
                    }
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
                        // 依赖只剩残缺目录（exe 在但探测失败）时走修复路径替换，否则预检会以“已安装”拦住自动重装。
                        await InstallCoreAsync(depId,
                            new InstallOptions(depLocal, Repair: File.Exists(dep.ExePath(_root))),
                            progress, ct, visited, outermost: false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        throw new ProvisionException($"依赖 {dep.Name} 安装失败，{descriptor.Name} 未安装：{ex.Message}", inner: ex);
                    }
                }

                return await InstallInternalAsync(id, options, progress, ct, acquireComponentGate: false);
            }
            finally
            {
                if (componentGateHeld) CrossProcessGate.ExitComponent(_root.RootPath, id);
            }
        }
        finally
        {
            if (provisionGateHeld) CrossProcessGate.ExitProvision(_root.RootPath);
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
            if (!CrossProcessGate.TryEnterComponent(_root.RootPath, id))
                throw new ProvisionException($"{descriptor.Name} 正在由另一个启动/停止/安装操作使用，请稍候");
            componentGateHeld = true;
        }
        try
        {
            if (_supervisor.SnapshotOf(id).Runtime == RuntimeState.Running)
                throw new ProvisionException($"{descriptor.Name} 正在运行，请先停止后再安装/修复");

            SweepStaging(id);
            Report(progress, id, "preflight", "正在预检（磁盘空间、可写性、下载源）...", -1);
            var prevalidatedCache = await PreflightAsync(entry, descriptor, options, ct);

            var zipPath = await AcquireZipAsync(entry, options, progress, ct, prevalidatedCache);
            var source = options.LocalZipPath is not null ? "local" : "download";

            Report(progress, id, "extract", "正在解压到暂存目录...", -1);
            var stagingDir = Path.Combine(_root.StagingDir, $"{id}-{Guid.NewGuid():N}");
            string? backupDir = null;
            string? targetDir = null;
            var movedIn = false;
            try
            {
                Directory.CreateDirectory(stagingDir);
                var extractCap = entry.EstimatedDiskBytes > 0
                    ? entry.EstimatedDiskBytes * 2 + 64L * 1024 * 1024
                    : 0;
                ExtractZipSafely(zipPath, stagingDir, entry.StripTopFolder, ct,
                    maxTotalBytes: extractCap, maxEntries: 1_000_000,
                    onSkipped: skipped => _log.Warn($"安装 {descriptor.Name}：{skipped}"));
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
                        if (dst.EndsWith(".options", StringComparison.OrdinalIgnoreCase) && !StripUtf8Bom(dst))
                            _log.Warn($"修复恢复配置时 BOM 清理失败，ES 可能因此启动失败：{dst}");
                    }
                    // 程序目录内的数据（如 Nacos 的 Derby 数据 nacos\data）整树拷回，不得随修复清空。
                    foreach (var relDir in descriptor.PreserveDirsOnRepair)
                    {
                        var inner = InnerRel(descriptor, relDir);
                        var src = Path.Combine(backupDir, inner);
                        if (!Directory.Exists(src)) continue;
                        CopyDirectory(src, Path.Combine(stagingDir, inner));
                    }
                }

                Directory.Move(stagingDir, targetDir);
                movedIn = true;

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
                                // 冒烟失败先尽力停掉可能还在跑的实例再登记，避免留下无主运行进程。
                                try { await _supervisor.StopHeldAsync(id, null, CancellationToken.None); } catch { }
                                var stillRunning = false;
                                try { stillRunning = _supervisor.SnapshotOf(id).Runtime == RuntimeState.Running; } catch { }
                                var result = new ProvisionResult(entry.Version, source, Verified: false, NeedsRepair: true,
                                    $"已落位但冒烟验证失败：{ex.Message}。{(stillRunning ? "组件可能仍在运行，请先停止再修复。" : "")}日志：{descriptor.MainLogPath(_root)}");
                                _log.Warn($"安装冒烟失败 {descriptor.Name}：{ex.Message}（仍在运行={stillRunning}）");
                                throw new ProvisionException(result.Note!, result, ex);
                            }
                            break;
                        default:
                            throw new ProvisionException($"未知安装动作 {action}（组件 {entry.Id}），已中止安装；该清单条目不合规");
                    }
                }

                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    TryDeleteDir(backupDir);
                    if (Directory.Exists(backupDir))
                        _log.Warn($"旧安装备份清理失败，保留在 {backupDir}（可能被占用，可手动删除）");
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
                // 全新安装已落位后的任何失败（含取消）：登记为 NeedsRepair，避免下轮扫描把
                // 初始化未完成的残缺安装误接管为 Installed，且预检拦截正常重装。
                if (movedIn && ex is not ProvisionException { Partial: not null })
                {
                    var result = new ProvisionResult(entry.Version, source, Verified: false, NeedsRepair: true,
                        $"已落位但后续步骤失败：{ex.Message}。可执行修复重试，日志：{descriptor.MainLogPath(_root)}");
                    _log.Warn($"安装落位后失败 {descriptor.Name}：{ex.Message}（已登记待修复）");
                    throw new ProvisionException(result.Note!, result, ex);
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
            if (componentGateHeld) CrossProcessGate.ExitComponent(_root.RootPath, id);
        }
    }

    /// <summary>组件的用户配置（相对根目录），修复时需原样保留。单一真源是描述符的 ConfigFiles。</summary>
    private static string[] ConfigRelPaths(ComponentDescriptor d) => d.ConfigFiles;

    /// <summary>把根相对路径转成组件目录内的相对路径（去掉首段组件目录名）。</summary>
    private static string InnerRel(ComponentDescriptor d, string rootRel)
    {
        var norm = rootRel.Replace('\\', '/');
        var prefix = d.DirName + "/";
        return (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? norm[prefix.Length..] : norm)
            .Replace('/', Path.DirectorySeparatorChar);
    }

    internal static void CopyDirectory(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(srcDir))
        {
            var dest = Path.Combine(dstDir, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyDirectory(entry, dest);
            else File.Copy(entry, dest, overwrite: true);
        }
    }

    /// <returns>true 表示已无 BOM（清理成功或本无 BOM）；false 表示读写失败，调用方记警告。</returns>
    private static bool StripUtf8Bom(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                AtomicFile.WriteBytes(path, bytes[3..]);
            return true;
        }
        catch { return false; }
    }

    private static string ExpectedInnerExe(CatalogEntry entry)
    {
        var rel = entry.ExpectedExeRel.Replace('\\', '/');
        var slash = rel.IndexOf('/');
        return slash >= 0 ? rel[(slash + 1)..].Replace('/', Path.DirectorySeparatorChar) : rel;
    }

    private async Task<string> AcquireZipAsync(CatalogEntry entry, InstallOptions options,
        IProgress<OperationProgress>? progress, CancellationToken ct, string? prevalidatedCachePath = null)
    {
        // 预检已验证的缓存包直接复用（安装全程持全局安装门，不会被另一进程改动），省一次全量哈希。
        if (prevalidatedCachePath is not null && File.Exists(prevalidatedCachePath))
        {
            Report(progress, entry.Id, "download", "本地缓存的安装包校验通过，跳过下载", 100);
            return prevalidatedCachePath;
        }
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

    /// <summary>峰值磁盘需求：解压后大小 +（在线下载时的包大小）+（修复时保留旧目录备份的同等大小）。本地 zip 不复制故不再乘。</summary>
    internal static long RequiredDiskBytes(CatalogEntry entry, bool online, bool repairWithExistingTarget)
    {
        var unpacked = entry.UnpackedBytes > 0 ? entry.UnpackedBytes : entry.EstimatedDiskBytes;
        var need = unpacked;
        if (online) need += Math.Max(0, entry.SizeBytes);
        if (repairWithExistingTarget) need += unpacked;
        return need;
    }

    /// <returns>校验通过的缓存包路径（在线且缓存命中时非空），供 AcquireZipAsync 复用跳过重复哈希。</returns>
    private async Task<string?> PreflightAsync(CatalogEntry entry, ComponentDescriptor descriptor,
        InstallOptions options, CancellationToken ct)
    {
        var problems = new List<string>();
        string? prevalidatedCache = null;

        // 根目录可写（随机探测文件名，不截断同名残留文件）
        var probe = Path.Combine(_root.RootPath, $".preflight-write-test-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch
        {
            problems.Add("根目录不可写，请把程序放到普通用户可写的目录（不要放系统目录）");
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
        }

        // 磁盘空间：按真实峰值估算。在线 = 包(下载落盘) + 解压 staging；修复再叠一份旧目录备份。
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_root.RootPath)!);
            var need = RequiredDiskBytes(entry, online: options.LocalZipPath is null,
                repairWithExistingTarget: options.Repair && Directory.Exists(descriptor.DirPath(_root)));
            if (drive.AvailableFreeSpace < need)
                problems.Add($"磁盘空间不足：需要约 {HashUtil.FormatBytes(need)}，可用 {HashUtil.FormatBytes(drive.AvailableFreeSpace)}");
        }
        catch { /* 盘符信息不可用不阻断 */ }

        // 目标已存在且非修复：exe 在则已安装；目录在但 exe 不在多半是误删 exe/残留目录，
        // 若放行到落位 Directory.Move 必然抛裸 IOException 并反复失败，预检直接指出。
        if (!options.Repair && File.Exists(descriptor.ExePath(_root)))
        {
            problems.Add(VersionProbe.Probe(descriptor, _root) is null
                ? $"{descriptor.Name} 的程序文件不完整（主程序在但版本探测失败），位于 {descriptor.DirPath(_root)}；请先接管确认，或选择修复/重装"
                : $"{descriptor.Name} 已安装在 {descriptor.DirPath(_root)}；请先接管现有安装，或选择修复/重装");
        }
        else if (!options.Repair && Directory.Exists(descriptor.DirPath(_root)))
            problems.Add($"{descriptor.Name} 的目录 {descriptor.DirPath(_root)} 已存在但程序不完整（缺少主程序）；请先删除该残留目录后重试，或选择修复/重装");

        // Nacos 依赖外部 JDK（官方包不自带）：解析不到合格 Java 直接在预检阻断，不下载组件包。
        if (descriptor.Id == "nacos")
        {
            var (_, javaError) = _javaResolve();
            if (javaError is not null) problems.Add(javaError);
        }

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
                    if (hasValidCache) prevalidatedCache = cached;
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
                        using var resp = await Downloader.ClientFor(url)
                            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        // 只有 2xx/206/416 算可达：404/403 的镜像预检放行、下载时才爆 generic 错误没有意义。
                        var code = (int)resp.StatusCode;
                        if (code is >= 200 and < 300 or 416) { reachable = true; break; }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { /* 尝试下一个来源 */ }
                }
                if (!reachable) problems.Add("下载源不可达，请检查网络，或改用本地压缩包安装");
            }
        }

        if (problems.Count > 0)
            throw new ProvisionException("安装预检未通过：" + string.Join("；", problems));
        return prevalidatedCache;
    }

    /// <summary>安全解压：拒绝绝对路径与 .. 条目（防 zip-slip），按需剥离顶层目录。</summary>
    public static void ExtractZipSafely(string zipPath, string destDir, string? stripTopFolder, CancellationToken ct = default)
        => ExtractZipSafely(zipPath, destDir, stripTopFolder, ct, maxTotalBytes: 0, maxEntries: 0, onSkipped: null);

    /// <summary>
    /// 安全解压（带上限）：条目数/总解压字节超限即中止并删除半截文件（防解压炸弹）；
    /// 不安全条目跳过并回调留痕。流式拷贝使取消在块间生效。
    /// </summary>
    public static void ExtractZipSafely(string zipPath, string destDir, string? stripTopFolder, CancellationToken ct,
        long maxTotalBytes, int maxEntries, Action<string>? onSkipped)
    {
        Directory.CreateDirectory(destDir);
        var destFull = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        if (maxEntries > 0 && archive.Entries.Count > maxEntries)
            throw new ProvisionException($"压缩包条目数 {archive.Entries.Count} 超过上限 {maxEntries}，已拒绝解压");
        long totalWritten = 0;
        var buffer = new byte[128 * 1024];
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var rel = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrEmpty(rel) || rel.EndsWith('/')) continue;
            if (rel.StartsWith('/') || rel.Contains(':')) { onSkipped?.Invoke($"跳过绝对路径条目：{entry.FullName}"); continue; }
            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (stripTopFolder is not null && parts.Length > 0 &&
                string.Equals(parts[0], stripTopFolder, StringComparison.OrdinalIgnoreCase))
                parts = parts[1..];
            if (parts.Length == 0 || parts.Any(p => p == ".." || p == ".")) { onSkipped?.Invoke($"跳过不安全路径条目：{entry.FullName}"); continue; }
            var target = Path.GetFullPath(Path.Combine(destDir, string.Join(Path.DirectorySeparatorChar.ToString(), parts)));
            if (!target.StartsWith(destFull, StringComparison.OrdinalIgnoreCase))
                throw new ProvisionException($"压缩包包含不安全路径条目：{entry.FullName}");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var overLimit = false;
            using (var input = entry.Open())
            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    totalWritten += read;
                    if (maxTotalBytes > 0 && totalWritten > maxTotalBytes) { overLimit = true; break; }
                    output.Write(buffer, 0, read);
                }
            }
            if (overLimit)
            {
                try { File.Delete(target); } catch { }
                throw new ProvisionException(
                    $"解压总大小超过安全上限 {HashUtil.FormatBytes(maxTotalBytes)}，压缩包异常已中止解压：{entry.FullName}");
            }
        }
    }

    /// <summary>数据目录是否已有真实初始化数据（ibdata1 或系统库目录）。仅有 auto.cnf 等残留不算。</summary>
    internal static bool IsMysqlDataInitialized(string dataDir) =>
        File.Exists(Path.Combine(dataDir, "ibdata1")) || Directory.Exists(Path.Combine(dataDir, "mysql"));

    /// <summary>清理未初始化数据目录的失败残留；已初始化则绝不删除任何文件。</summary>
    internal static void CleanUninitializedMysqlDataDir(string dataDir)
    {
        if (IsMysqlDataInitialized(dataDir) || !Directory.Exists(dataDir)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(dataDir))
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
    }

    private async Task InitMysqlAsync(IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var d = Descriptors.ById("mysql")!;
        var dataDir = d.DataPath(_root);
        Directory.CreateDirectory(dataDir);
        var marker = Path.Combine(dataDir, ".middleware-console-initialized");
        var initialized = IsMysqlDataInitialized(dataDir);
        if (!initialized)
        {
            // 未初始化残留（如失败启动生成的 auto.cnf）：此时绝无真实数据，自动清理后走全新初始化，不再让用户对着损坏目录反复失败。
            var hadResidue = Directory.EnumerateFileSystemEntries(dataDir).Any();
            CleanUninitializedMysqlDataDir(dataDir);
            if (hadResidue)
                _log.Info("MySQL 数据目录未初始化，已清理失败残留并重新初始化");
        }
        if (File.Exists(marker) && initialized)
        {
            _log.Info("MySQL 初始化完成标记已存在，跳过初始化");
            return;
        }
        var existing = initialized;

        // 端口取自刚生成的配置并校验有效，且启动临时实例前必须空闲。
        var cfg = new ConfigStore(_root);
        cfg.Reload();
        if (cfg.GetPort("mysql") is not int port)
        {
            var err = cfg.ErrorsForComponent(d).Select(kv => kv.Value).FirstOrDefault() ?? "端口配置缺失或无效";
            throw new ProvisionException($"MySQL 配置错误，无法初始化：{err}");
        }
        if (TcpTable.PortOwner(port) is int occupiedBy)
            throw new ProvisionException($"MySQL 初始化失败：端口 {port} 已被其他进程占用（PID {occupiedBy}）。\r\n下一步：先停止占用该端口的 MySQL（可能是另一套运行时），或在 MySQL 页把端口改成空闲端口（如 3308），然后执行修复（repair mysql）重新初始化。");

        Directory.CreateDirectory(_root.ToolLogDir);
        var initLog = Path.Combine(_root.ToolLogDir, "mysql-init.log");
        var defaultsFile = Path.Combine(d.DirPath(_root), "my.ini");
        var mysqldExe = d.ExePath(_root);
        var adminExe = Path.Combine(d.DirPath(_root), "bin", "mysqladmin.exe");

        if (existing)
        {
            // 数据非空但没有完成标记：要么是旧安装接管（root/root 已完整），要么是上次初始化中断在设密码前。
            // 起临时实例分别试两种登录：root/root 可用则认定完整并补标记；空密码可用则续跑 ALTER；
            // 都不行则明确报错指引，不再静默跳过留下永远修不好的状态。
            await RunMysqlTempInstanceAsync(d, port, defaultsFile, mysqldExe, adminExe, ct,
                async (launchedPid, launchStartUtc, readyMode) =>
                {
                    if (readyMode == MysqlReadyMode.RootPassword)
                    {
                        _log.Info("MySQL 数据目录已非空且 root/root 可登录，认定为已完整初始化，补写完成标记");
                        MarkMysqlInitialized(marker);
                        return;
                    }
                    EnsureMysqlTempOwner(d, port, launchedPid, launchStartUtc);
                    await AlterMysqlRootPasswordAsync(d, port, ct);
                    MarkMysqlInitialized(marker);
                });
            Report(progress, "mysql", "initMysql", "MySQL 初始化完成（接管已有数据目录）", 100);
            return;
        }

        var (initCode, initOut) = await Proc.RunAsync(
            Proc.Hidden(mysqldExe, [$"--defaults-file={defaultsFile}", "--initialize-insecure", "--console"], d.DirPath(_root)),
            180000, ct);
        await File.WriteAllTextAsync(initLog, initOut, CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (initCode != 0)
            throw new ProvisionException($"MySQL 初始化失败，详见 {initLog}：{initOut[^Math.Min(500, initOut.Length)..]}");

        // 起一次空密码实例 -> 设置 root/root、建 test 库 -> 优雅关闭（helper 内统一收尾）。
        // 期间必须确认端口属于我们刚启动的临时实例（MySQL Windows 版可能是父/子两个
        // mysqld 进程，监听者可能是子进程），绝不能误发 SQL 到别的 MySQL。
        await RunMysqlTempInstanceAsync(d, port, defaultsFile, mysqldExe, adminExe, ct,
            async (launchedPid, launchStartUtc, readyMode) =>
            {
                if (readyMode == MysqlReadyMode.RootPassword)
                {
                    MarkMysqlInitialized(marker);
                    return;
                }
                EnsureMysqlTempOwner(d, port, launchedPid, launchStartUtc);
                await AlterMysqlRootPasswordAsync(d, port, ct);
                MarkMysqlInitialized(marker);
            });
        Report(progress, "mysql", "initMysql", "MySQL 初始化完成", 100);
    }

    private enum MysqlReadyMode { Passwordless, RootPassword }

    private void MarkMysqlInitialized(string marker)
    {
        try { File.WriteAllText(marker, DateTimeOffset.Now.ToString("o")); }
        catch (Exception ex) { _log.Warn($"MySQL 初始化完成标记写入失败（下次可能重复走接管判定）：{ex.Message}"); }
    }

    private void EnsureMysqlTempOwner(ComponentDescriptor d, int port, int launchedPid, DateTime launchStartUtc)
    {
        var owner = TcpTable.PortOwner(port);
        if (owner is not int ownerPid || !IsMysqlLaunchOwner(d, ownerPid, launchedPid, launchStartUtc))
            throw new ProvisionException(
                $"MySQL 初始化中止：端口 {port} 当前归属 PID {owner?.ToString() ?? "未知"}，不是刚启动的临时实例（PID {launchedPid}），已拒绝在其上执行初始化 SQL");
    }

    private async Task AlterMysqlRootPasswordAsync(ComponentDescriptor d, int port, CancellationToken ct)
    {
        var clientExe = Path.Combine(d.DirPath(_root), "bin", "mysql.exe");
        var (altersCode, alterOut) = await Proc.RunAsync(Proc.Hidden(clientExe,
            ["-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "--skip-password", "-e",
             "ALTER USER 'root'@'localhost' IDENTIFIED BY 'root'; CREATE DATABASE IF NOT EXISTS test CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;"],
            d.DirPath(_root)), 60000, ct);
        ct.ThrowIfCancellationRequested();
        if (altersCode != 0) throw new ProvisionException($"MySQL 设置 root 密码/创建 test 库失败：{alterOut}");
    }

    /// <summary>
    /// 起一次临时 mysqld 探活（空密码/root 两种模式都试）→ 执行 body → 优雅关闭并等进程全退。
    /// 启动器秒退且无自有进程时快速失败（数据目录疑似损坏），不必等满 60 秒。
    /// </summary>
    private async Task RunMysqlTempInstanceAsync(
        ComponentDescriptor d,
        int port,
        string defaultsFile,
        string mysqldExe,
        string adminExe,
        CancellationToken ct,
        Func<int, DateTime, MysqlReadyMode, Task> body)
    {
        int? launchedPid = null;
        try
        {
            var launchStartUtc = DateTime.UtcNow;
            launchedPid = Proc.StartDetached(mysqldExe, [$"--defaults-file={defaultsFile}"], d.DirPath(_root));

            async Task<int?> PingAsync(bool withPassword)
            {
                var args = withPassword
                    ? new[] { "--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "-proot", "ping" }
                    : new[] { "--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "ping" };
                var (code, _) = await Proc.RunAsync(Proc.Hidden(adminExe, args), 10000, ct);
                return code;
            }

            var deadline = DateTime.UtcNow.AddSeconds(60);
            MysqlReadyMode? ready = null;
            DateTime? deadSince = null;
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (await PingAsync(withPassword: false) == 0) { ready = MysqlReadyMode.Passwordless; break; }
                ct.ThrowIfCancellationRequested();
                if (await PingAsync(withPassword: true) == 0) { ready = MysqlReadyMode.RootPassword; break; }
                ct.ThrowIfCancellationRequested();
                if (!IsProcessAlive(launchedPid.Value) && FindOwnedMysqlPids(d).Count == 0)
                {
                    deadSince ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - deadSince.Value > TimeSpan.FromSeconds(3))
                        throw new ProvisionException(
                            $"MySQL 初始化临时实例启动后立即退出且无法登录（端口 {port} 无响应）。数据目录可能已损坏或初始化中断，请查看日志 {d.MainLogPath(_root)}；如确认数据可弃，删除 data\\mysql 目录内容后重试");
                }
                else deadSince = null;
                await Task.Delay(1000, ct);
            }
            if (ready is null)
                throw new ProvisionException("MySQL 初始化后实例未就绪，请查看日志：" + d.MainLogPath(_root));

            EnsureMysqlTempOwner(d, port, launchedPid.Value, launchStartUtc);
            await body(launchedPid.Value, launchStartUtc, ready.Value);

            // 优雅关闭（此时密码已是 root/root 两种路径都成立）并等端口与进程彻底释放，
            // 避免后续冒烟启动的新实例拿不到 ibdata1 写权限。
            await Proc.RunAsync(Proc.Hidden(adminExe,
                ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", "root", "-proot", "shutdown"]), 30000, ct);
            ct.ThrowIfCancellationRequested();
            var stopDeadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < stopDeadline && TcpTable.PortOwner(port) is not null)
                await Task.Delay(500, ct);
            var exitDeadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < exitDeadline &&
                   (IsProcessAlive(launchedPid.Value) || FindOwnedMysqlPids(d).Count > 0))
                await Task.Delay(300, ct);
            if (IsProcessAlive(launchedPid.Value) || FindOwnedMysqlPids(d).Count > 0)
                throw new ProvisionException("MySQL 初始化实例未能在关闭后退出，已取消后续启动");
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

    // 进程工具统一走 Proc（单一真源），这里保留薄封装以免调用点改动面过大。
    private List<int> FindOwnedMysqlPids(ComponentDescriptor d) => Proc.FindOwnedPids(d, _root);

    private static string? ProcessPathOf(int pid) => Proc.PathOf(pid);

    private static bool IsProcessAlive(int pid) => Proc.IsAlive(pid);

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
        ThrowIfReadOnly("移除组件");
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        // Erlang 是 RabbitMQ 的运行时依赖：RabbitMQ 还在时单独移除会把它弄坏且当场看不出来。
        if (id == "erlang")
        {
            var rabbit = Descriptors.ById("rabbitmq")!;
            if (File.Exists(rabbit.ExePath(_root)))
                throw new ProvisionException("RabbitMQ 仍在使用此 Erlang 运行时，请先移除 RabbitMQ，再移除 Erlang");
        }
        if (!CrossProcessGate.TryEnterProvision(_root.RootPath))
            throw new ProvisionException("另一个安装/修复/移除操作正在进行，请稍候");
        try
        {
            if (!CrossProcessGate.TryEnterComponent(_root.RootPath, id))
                throw new ProvisionException($"{d.Name} 正在由另一个启动/停止/安装操作使用，请稍候");
            try
            {
                ct.ThrowIfCancellationRequested();
                // 停止失败/取消必须中止移除，绝不能吞掉异常后继续删程序目录。
                await _supervisor.StopHeldAsync(id, null, ct);
                ct.ThrowIfCancellationRequested();

                var dir = d.DirPath(_root);
                if (Directory.Exists(dir))
                {
                    // 数据位于程序目录内（nacos\data）的组件：未勾选删数据时先挪走数据、删程序后还原，
                    // 保持“移除默认保数据”的通用语义。失败尽力还原再报错。
                    string? preservedRoot = null;
                    var moved = new List<(string TempDest, string RealSrc)>();
                    try
                    {
                        if (!deleteData && d.PreserveDirsOnRepair.Length > 0)
                        {
                            preservedRoot = Path.Combine(_root.StagingDir, $"{id}-preserve-{Guid.NewGuid():N}");
                            foreach (var relDir in d.PreserveDirsOnRepair)
                            {
                                var realSrc = Path.Combine(_root.RootPath, relDir.Replace('/', Path.DirectorySeparatorChar));
                                if (!Directory.Exists(realSrc)) continue;
                                // 联接（junction）指向根 data\ 下的真实目录：目标不随程序目录被删，无需挪动。
                                if ((File.GetAttributes(realSrc) & FileAttributes.ReparsePoint) != 0) continue;
                                var tempDest = Path.Combine(preservedRoot, InnerRel(d, relDir));
                                Directory.CreateDirectory(Path.GetDirectoryName(tempDest)!);
                                Directory.Move(realSrc, tempDest);
                                moved.Add((tempDest, realSrc));
                            }
                        }
                        Directory.Delete(dir, recursive: true);
                        foreach (var (tempDest, realSrc) in moved)
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(realSrc)!);
                            Directory.Move(tempDest, realSrc);
                        }
                        if (preservedRoot is not null) TryDeleteDir(preservedRoot);
                    }
                    catch (IOException ex)
                    {
                        foreach (var (tempDest, realSrc) in moved)
                        {
                            try
                            {
                                if (Directory.Exists(tempDest) && !Directory.Exists(realSrc))
                                {
                                    Directory.CreateDirectory(Path.GetDirectoryName(realSrc)!);
                                    Directory.Move(tempDest, realSrc);
                                }
                            }
                            catch { }
                        }
                        throw new ProvisionException(
                            $"删除程序目录失败（可能有进程仍在引用，如 Erlang 的 epmd 守护进程）：{ex.Message}", inner: ex);
                    }
                }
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
                _log.Info(id == "erlang" && deleteData
                    ? $"已移除 {d.Name}（deleteData 忽略：Erlang 与 RabbitMQ 共用数据目录，未删）"
                    : $"已移除 {d.Name}（deleteData={deleteData}, deleteLogs={deleteLogs}）");
            }
            finally
            {
                CrossProcessGate.ExitComponent(_root.RootPath, id);
            }
        }
        finally
        {
            CrossProcessGate.ExitProvision(_root.RootPath);
        }
    }

    /// <summary>
    /// 清扫该组件的残留暂存/备份目录：能走到这里说明安装门已持有，任何 {id}-* 目录都属于已死的操作。
    /// 被占用的清不掉时记警告留痕，不再静默累积（单次可达 GB 级）。
    /// </summary>
    private void SweepStaging(string id)
    {
        try
        {
            if (!Directory.Exists(_root.StagingDir)) return;
            foreach (var entryDir in Directory.EnumerateDirectories(_root.StagingDir))
            {
                var name = Path.GetFileName(entryDir);
                if (!name.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteDir(entryDir);
                if (Directory.Exists(entryDir))
                    _log.Warn($"残留暂存目录清理失败（可能被占用）：{entryDir}");
                else
                    _log.Info($"已清理残留暂存目录：{entryDir}");
            }
        }
        catch (Exception ex) { _log.Warn($"清扫暂存目录失败：{ex.Message}"); }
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
