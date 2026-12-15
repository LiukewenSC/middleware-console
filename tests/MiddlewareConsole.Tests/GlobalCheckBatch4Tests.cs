using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

/// <summary>全局检查第 4 批：下载续传/超时、解压上限、依赖传递、MySQL 初始化标记、暂存清扫、模板引用。</summary>
public class GlobalCheckBatch4Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-gc4-" + Guid.NewGuid().ToString("N"));

    public GlobalCheckBatch4Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private RootContext NewRoot()
    {
        var root = new RootContext(Path.Combine(_dir, "root-" + Guid.NewGuid().ToString("N")));
        root.EnsureLayout();
        return root;
    }

    private void WriteFile(RootContext root, string rel, string content)
    {
        var path = Path.Combine(root.RootPath, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private string MakeZip(string name, IEnumerable<(string Entry, string Content)> entries)
    {
        var path = Path.Combine(_dir, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = archive.CreateEntry(entryName);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return path;
    }

    private string MakeZipWithBytes(string name, IEnumerable<(string Entry, byte[] Content)> entries)
    {
        var path = Path.Combine(_dir, name);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (entryName, content) in entries)
            {
                var entry = archive.CreateEntry(entryName);
                using var stream = entry.Open();
                stream.Write(content, 0, content.Length);
            }
        }
        return path;
    }

    private Provisioner MakeProvisioner(RootContext root, Catalog catalog)
    {
        var log = new DevLog(root);
        var config = new ConfigStore(root);
        var supervisor = new Supervisor(root, config, log, () => false,
            _ => (InstallState.NotInstalled, null));
        return new Provisioner(root, catalog, supervisor, log);
    }

    private static CatalogEntry Entry(string id, string version, string url, string sha,
        string expectedExe, string[] actions, string? strip, string[]? deps = null) => new()
        {
            Id = id, Version = version, Urls = [url], Sha256 = sha,
            SizeBytes = 1000, UnpackedBytes = 2000,
            StripTopFolder = strip, ExpectedExeRel = expectedExe,
            PostInstallActions = actions, Dependencies = deps ?? [],
        };

    // ------------------------------------------------------------ Downloader

    [Fact]
    public async Task Downloader_WrongContentRange_RestartsFromScratchInsteadOfCorruptingPart()
    {
        var content = new byte[128 * 1024];
        for (var i = 0; i < content.Length; i++) content[i] = (byte)(i % 251);
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serverCts = new CancellationTokenSource();
        var firstServed = false;
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                try
                {
                    if (!firstServed)
                    {
                        firstServed = true;
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = content.Length;
                        await ctx.Response.OutputStream.WriteAsync(content.AsMemory(0, 32 * 1024), serverCts.Token);
                        ctx.Response.Abort();
                        continue;
                    }
                    // 恶意/有 bug 的镜像：Range 请求却回 206 但范围从 0 开始（应触发客户端整文件重下）。
                    ctx.Response.StatusCode = 206;
                    ctx.Response.ContentLength64 = content.Length;
                    ctx.Response.Headers["Content-Range"] = $"bytes 0-{content.Length - 1}/{content.Length}";
                    await ctx.Response.OutputStream.WriteAsync(content, serverCts.Token);
                }
                finally { try { ctx.Response.Close(); } catch { } }
            }
        });

        try
        {
            var part = Path.Combine(_dir, "dl.bin.part");
            var url = $"http://127.0.0.1:{port}/file.zip";
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Downloader.DownloadAsync([url], part, content.Length, null, CancellationToken.None));
            Assert.True(new FileInfo(part).Length < content.Length);
            await Downloader.DownloadAsync([url], part, content.Length, null, CancellationToken.None);
            Assert.Equal(content, File.ReadAllBytes(part));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task Downloader_HeaderStall_TimesOutWithClearMessage()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                try
                {
                    await Task.Delay(4000, serverCts.Token).ContinueWith(_ => { });
                    var body = new byte[] { 1, 2, 3 };
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body);
                }
                catch { }
                finally { try { ctx.Response.Close(); } catch { } }
            }
        });

        var previousTimeout = Downloader.StallTimeout;
        Downloader.StallTimeout = TimeSpan.FromSeconds(1);
        try
        {
            var sw = Stopwatch.StartNew();
            var part = Path.Combine(_dir, "stall.bin.part");
            var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
                Downloader.DownloadAsync([$"http://127.0.0.1:{port}/file.zip"], part, 3, null, CancellationToken.None));
            sw.Stop();
            Assert.Contains("响应超时", ex.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"响应头停滞应快速超时，实际 {sw.Elapsed}");
        }
        finally
        {
            Downloader.StallTimeout = previousTimeout;
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    // ------------------------------------------------------------ 解压

    [Fact]
    public void ExtractZipSafely_CapExceeded_ThrowsAndRemovesPartial()
    {
        var zip = Path.Combine(_dir, "bomb.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("big.bin");
            using var writer = new StreamWriter(entry.Open());
            writer.Write(new string('a', 2_000_000));
        }
        var dest = Path.Combine(_dir, "extract-cap");
        Assert.Throws<ProvisionException>(() =>
            Provisioner.ExtractZipSafely(zip, dest, null, CancellationToken.None,
                maxTotalBytes: 1_000_000, maxEntries: 100, onSkipped: null));
        Assert.False(File.Exists(Path.Combine(dest, "big.bin")), "超限的半截文件应被删除");
    }

    [Fact]
    public void ExtractZipSafely_SkippedUnsafeEntriesAreReported()
    {
        var zip = MakeZip("slip.zip",
        [
            ("../evil.txt", "evil"),
            ("/abs.txt", "abs"),
            ("good.txt", "good"),
        ]);
        var dest = Path.Combine(_dir, "extract-slip");
        var skipped = new List<string>();
        Provisioner.ExtractZipSafely(zip, dest, null, CancellationToken.None,
            maxTotalBytes: 0, maxEntries: 0, onSkipped: skipped.Add);
        Assert.True(File.Exists(Path.Combine(dest, "good.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
        Assert.Equal(2, skipped.Count);
    }

    [Fact]
    public void RequiredDiskBytes_AccountsPeakUsage()
    {
        var e = Entry("redis", "1", "https://example.invalid/r.zip", new string('a', 64),
            "redis/redis-server.exe", [], null);
        e.SizeBytes = 100;
        e.UnpackedBytes = 1000;
        Assert.Equal(1000, Provisioner.RequiredDiskBytes(e, online: false, repairWithExistingTarget: false));
        Assert.Equal(1100, Provisioner.RequiredDiskBytes(e, online: true, repairWithExistingTarget: false));
        Assert.Equal(2000, Provisioner.RequiredDiskBytes(e, online: false, repairWithExistingTarget: true));
        Assert.Equal(2100, Provisioner.RequiredDiskBytes(e, online: true, repairWithExistingTarget: true));
    }

    // ------------------------------------------------------------ 依赖

    [Fact]
    public async Task TransitiveDependencies_InstalledRecursively()
    {
        var root = NewRoot();
        var erlangZip = MakeZip("erlang.zip", [("bin/erl.exe", "erl")]);
        var redisZip = MakeZip("redis.zip", [("top/redis-server.exe", "redis")]);
        var esZip = MakeZip("es.zip", [("top/bin/elasticsearch.bat", "es")]);
        var catalog = new Catalog();
        catalog.Components =
        [
            Entry("erlang", "1", "https://example.invalid/erlang.zip", HashUtil.Sha256File(erlangZip),
                "erlang/bin/erl.exe", [], null),
            Entry("redis", "1", "https://example.invalid/redis.zip", HashUtil.Sha256File(redisZip),
                "redis/redis-server.exe", [], "top", ["erlang"]),
            Entry("es", "1", "https://example.invalid/es.zip", HashUtil.Sha256File(esZip),
                "elasticsearch/bin/elasticsearch.bat", [], "top", ["redis"]),
        ];
        var provisioner = MakeProvisioner(root, catalog);
        var result = await provisioner.InstallAsync("es", new InstallOptions(esZip), null, CancellationToken.None);
        Assert.True(result.Verified);
        Assert.True(File.Exists(Path.Combine(root.RootPath, "erlang", "bin", "erl.exe")), "传递依赖 Erlang 应被装上");
        Assert.True(File.Exists(Path.Combine(root.RootPath, "redis", "redis-server.exe")), "直接依赖 Redis 应被装上");
        Assert.True(File.Exists(Path.Combine(root.RootPath, "elasticsearch", "bin", "elasticsearch.bat")));
    }

    [Fact]
    public async Task IncompleteErlangDependency_IsReinstalledNotTrusted()
    {
        var root = NewRoot();
        WriteFile(root, "erlang/bin/erl.exe", ""); // 残缺：只有空 exe，版本探测必然失败
        var erlangZip = MakeZip("erlang.zip", [("bin/erl.exe", "real-erl-content")]);
        var rabbitZip = MakeZip("rabbitmq.zip", [("top/sbin/rabbitmq-server.bat", "rabbit")]);
        File.Copy(rabbitZip, Path.Combine(_dir, "keep-rabbit.zip"), overwrite: true);
        var catalog = new Catalog();
        catalog.Components =
        [
            Entry("erlang", "1", "https://example.invalid/erlang.zip", HashUtil.Sha256File(erlangZip),
                "erlang/bin/erl.exe", [], null),
            Entry("rabbitmq", "1", "https://example.invalid/rabbitmq.zip", HashUtil.Sha256File(rabbitZip),
                "rabbitmq/sbin/rabbitmq-server.bat", [], "top", ["erlang"]),
        ];
        var provisioner = MakeProvisioner(root, catalog);
        await provisioner.InstallAsync("rabbitmq", new InstallOptions(rabbitZip), null, CancellationToken.None);
        var erlContent = File.ReadAllText(Path.Combine(root.RootPath, "erlang", "bin", "erl.exe"));
        Assert.Equal("real-erl-content", erlContent);
    }

    [Fact]
    public async Task RemoveErlang_WhenRabbitInstalled_ThrowsAndKeepsFiles()
    {
        var root = NewRoot();
        WriteFile(root, "rabbitmq/sbin/rabbitmq-server.bat", "rabbit");
        WriteFile(root, "erlang/bin/erl.exe", "erl");
        var provisioner = MakeProvisioner(root, Catalog.DefaultCatalog());
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.RemoveAsync("erlang", false, false, CancellationToken.None));
        Assert.Contains("RabbitMQ", ex.Message);
        Assert.True(File.Exists(Path.Combine(root.RootPath, "erlang", "bin", "erl.exe")));
    }

    // ------------------------------------------------------------ MySQL 标记

    [Fact]
    public async Task MysqlInit_MarkerSkipsInitialization()
    {
        var root = NewRoot();
        WriteFile(root, "data/mysql/.middleware-console-initialized", "2026-01-01");
        WriteFile(root, "data/mysql/ibdata1", "initialized-data");
        var port = FreePort();
        var zip = MakeZip("mysql.zip",
        [
            ("top/bin/mysqld.exe", "fake-mysqld"),
            ("top/my.ini", $"[mysqld]\nport={port}\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\n[client]\nport={port}\n"),
        ]);
        var catalog = new Catalog();
        catalog.Components =
        [
            Entry("mysql", "1", "https://example.invalid/mysql.zip", HashUtil.Sha256File(zip),
                "mysql/bin/mysqld.exe", ["writeConfig", "initMysql"], "top"),
        ];
        var provisioner = MakeProvisioner(root, catalog);
        var result = await provisioner.InstallAsync("mysql", new InstallOptions(zip), null, CancellationToken.None);
        Assert.True(result.Verified);
        Assert.True(File.Exists(Path.Combine(root.RootPath, "data", "mysql", ".middleware-console-initialized")));
    }

    [Fact]
    public async Task MysqlInit_UnmarkedExistingData_FailsFastWithGuidance()
    {
        var root = NewRoot();
        WriteFile(root, "data/mysql/dummy.txt", "partial-init-leftover");
        var port = FreePort();
        var pingBytes = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "ping.exe"));
        var zip = MakeZipWithBytes("mysql2.zip",
        [
            ("top/bin/mysqld.exe", pingBytes),
            ("top/my.ini", Encoding.ASCII.GetBytes($"[mysqld]\nport={port}\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\n[client]\nport={port}\n")),
        ]);
        var catalog = new Catalog();
        catalog.Components =
        [
            Entry("mysql", "1", "https://example.invalid/mysql2.zip", HashUtil.Sha256File(zip),
                "mysql/bin/mysqld.exe", ["initMysql"], "top"),
        ];
        var provisioner = MakeProvisioner(root, catalog);
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("mysql", new InstallOptions(zip), null, CancellationToken.None));
        sw.Stop();
        // 无初始化标志的残留自动清理后走全新初始化；假 mysqld(ping) 初始化失败应快速给出指引而非等满超时。
        Assert.True(ex.Message.Contains("初始化失败"), ex.Message);
        Assert.False(File.Exists(Path.Combine(root.RootPath, "data", "mysql", "dummy.txt")));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(40), $"无法登录的残缺数据目录应快速失败而不是等满超时，实际 {sw.Elapsed}");
    }

    // ------------------------------------------------------------ 暂存清扫 / ConfigFiles / 模板

    [Fact]
    public async Task StagingSweep_CleansStaleDirsOnInstall()
    {
        var root = NewRoot();
        var stale = Path.Combine(root.StagingDir, "redis-stale999");
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, "junk.txt"), "junk");
        var zip = MakeZip("redis3.zip", [("top/redis-server.exe", "fake")]);
        var catalog = new Catalog();
        catalog.Components =
        [
            Entry("redis", "1", "https://example.invalid/redis3.zip", HashUtil.Sha256File(zip),
                "redis/redis-server.exe", ["writeConfig"], "top"),
        ];
        var provisioner = MakeProvisioner(root, catalog);
        await provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None);
        Assert.False(Directory.Exists(stale), "残留暂存目录应在安装开始时被清扫");
    }

    [Fact]
    public void DescriptorConfigFiles_CoverAllManagedAndPathFiles()
    {
        foreach (var d in Descriptors.Services)
        {
            var declared = d.ConfigFiles.Select(f => f.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in d.ManagedKeys.Concat(d.PathKeys.Cast<object>()))
            {
                var fileRel = key switch
                {
                    ManagedKeyDef m => m.FileRel,
                    PathKeyDef p => p.FileRel,
                    _ => throw new InvalidOperationException(),
                };
                Assert.True(declared.Contains(fileRel.Replace('\\', '/')),
                    $"{d.Id} 的文件 {fileRel} 不在 ConfigFiles 中（修复时会丢配置）");
            }
        }
    }

    [Fact]
    public void Templates_QuotedPathsSurviveHashSpaceInRoot_AndMysqlCreatesLogsDir()
    {
        var root = new RootContext(Path.Combine(_dir, "root #1"));
        root.EnsureLayout();
        Templates.WriteAll(Descriptors.ById("mysql")!, root, overwrite: true);
        Templates.WriteAll(Descriptors.ById("es")!, root, overwrite: true);

        var store = new ConfigStore(root);
        store.Reload();
        var basedir = Descriptors.ById("mysql")!.PathKeys.First(p => p.ConfigKey == "basedir");
        var basedirValue = store.GetPathValue(basedir) ?? "";
        Assert.Contains("#", basedirValue);
        Assert.Contains("root #1", basedirValue);

        var pathData = Descriptors.ById("es")!.PathKeys.First(p => p.ConfigKey == "path.data");
        Assert.Contains("#", store.GetPathValue(pathData) ?? "");

        Directory.Delete(root.LogsDir, recursive: true);
        Templates.WriteAll(Descriptors.ById("mysql")!, root, overwrite: true);
        Assert.True(Directory.Exists(root.LogsDir), "WriteMysql 应保证 log_error 的目录存在");
    }
}
