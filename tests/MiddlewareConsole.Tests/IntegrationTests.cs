using System.IO.Compression;
using System.Net;
using System.Text;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

public class IntegrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-it-" + Guid.NewGuid().ToString("N"));

    public IntegrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task Downloader_ResumeAfterInterrupt_Completes()
    {
        var content = new byte[256 * 1024];
        for (var i = 0; i < content.Length; i++) content[i] = (byte)(i % 251);
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serverCts = new CancellationTokenSource();
        var partialServed = false;
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                var range = ctx.Request.Headers["Range"];
                try
                {
                    if (range is not null && range.StartsWith("bytes="))
                    {
                        var startStr = range["bytes=".Length..].TrimEnd('-');
                        var start = long.Parse(startStr);
                        ctx.Response.StatusCode = 206;
                        ctx.Response.ContentLength64 = content.Length - start;
                        ctx.Response.Headers["Content-Range"] = $"bytes {start}-{content.Length - 1}/{content.Length}";
                        await ctx.Response.OutputStream.WriteAsync(content.AsMemory((int)start), serverCts.Token);
                    }
                    else if (!partialServed)
                    {
                        partialServed = true;
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = content.Length;
                        await ctx.Response.OutputStream.WriteAsync(content.AsMemory(0, 64 * 1024), serverCts.Token);
                        await ctx.Response.OutputStream.FlushAsync(serverCts.Token);
                        // 模拟连接中断：直接中断响应，不补足 Content-Length。
                        ctx.Response.Abort();
                        continue;
                    }
                    else
                    {
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = content.Length;
                        await ctx.Response.OutputStream.WriteAsync(content, serverCts.Token);
                    }
                }
                finally { try { ctx.Response.Close(); } catch { } }
            }
        });

        try
        {
            var part = Path.Combine(_dir, "file.zip.part");
            var url = $"http://127.0.0.1:{port}/file.zip";
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Downloader.DownloadAsync([url], part, content.Length, null, CancellationToken.None));
            var partialSize = new FileInfo(part).Length;
            Assert.True(partialSize > 0 && partialSize < content.Length, $"中断后应保留部分文件，实际 {partialSize}");

            await Downloader.DownloadAsync([url], part, content.Length, null, CancellationToken.None);
            var downloaded = File.ReadAllBytes(part);
            Assert.Equal(content, downloaded);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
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

    private Provisioner MakeProvisioner(RootContext root, Catalog catalog)
    {
        root.EnsureLayout();
        var log = new DevLog(root);
        var config = new ConfigStore(root);
        var supervisor = new Supervisor(root, config, log, () => false,
            _ => (InstallState.NotInstalled, null));
        return new Provisioner(root, catalog, supervisor, log);
    }

    private static Catalog RedisCatalog(string sha, long unpacked = 0)
    {
        var catalog = new Catalog();
        catalog.Components =
        [
            new CatalogEntry
            {
                Id = "redis", Version = "0-test",
                Urls = ["https://example.invalid/redis.zip"],
                Sha256 = sha, SizeBytes = 1000, UnpackedBytes = unpacked,
                StripTopFolder = "top", ExpectedExeRel = "redis/redis-server.exe",
                PostInstallActions = ["writeConfig"],
            },
        ];
        return catalog;
    }

    [Fact]
    public async Task Provisioner_BadLayout_RollsBackAndCleansStaging()
    {
        var root = new RootContext(Path.Combine(_dir, "root"));
        var zip = MakeZip("bad.zip", [("top/readme.txt", "hello")]);
        var provisioner = MakeProvisioner(root, RedisCatalog(HashUtil.Sha256File(zip)));
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None));
        Assert.Contains("缺少预期程序", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "redis")));
        Assert.Empty(Directory.EnumerateDirectories(root.StagingDir));
    }

    [Fact]
    public async Task Provisioner_DiskTooSmall_BlocksBeforeDownload()
    {
        var root = new RootContext(Path.Combine(_dir, "root2"));
        var zip = MakeZip("ok.zip", [("top/redis-server.exe", "fake")]);
        var provisioner = MakeProvisioner(root, RedisCatalog(HashUtil.Sha256File(zip), unpacked: 1_000_000_000_000_000L));
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None));
        Assert.Contains("磁盘空间不足", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "redis")));
    }

    [Fact]
    public void RootManager_Constraints_FlagProgramFilesAndLongPath()
    {
        var logRoot = new RootContext(_dir);
        var log = new DevLog(logRoot);

        var pfRoot = new RootContext(@"C:\Program Files\DBDevTest");
        var pf = new RootManager(pfRoot, new ConfigStore(pfRoot), log).CheckConstraints();
        Assert.Contains(pf.Errors, e => e.Contains("系统目录"));

        var longPath = "C:\\" + new string('a', 190);
        var lp = new RootManager(new RootContext(longPath), new ConfigStore(new RootContext(longPath)), log).CheckConstraints();
        Assert.Contains(lp.Errors, e => e.Contains("过长"));

        // 正常临时目录无约束错误（仅警告可接受）。
        var ok = new RootManager(logRoot, new ConfigStore(logRoot), log).CheckConstraints();
        Assert.Empty(ok.Errors);
    }
}
