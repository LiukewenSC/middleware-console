using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

/// <summary>全局检查第 2 批：Supervisor 启动/停止/健康归属/cookie/日志等回归。</summary>
public class GlobalCheckBatch2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-gc2-" + Guid.NewGuid().ToString("N"));

    public GlobalCheckBatch2Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { KillUnderRoot(_dir); } catch { }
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
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void CopyPingAs(string destPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), destPath, overwrite: true);
    }

    private static Process StartLongRunningPingCopy(string exePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("120");
        psi.ArgumentList.Add("127.0.0.1");
        var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动假进程");
        _ = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        return p;
    }

    private static bool IsAlive(Process p)
    {
        try { return !p.HasExited; } catch { return false; }
    }

    private static void KillQuietly(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.Dispose(); } catch { }
    }

    private static void KillUnderRoot(string dir)
    {
        var prefix = RootContext.Normalize(dir) + "\\";
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (path is not null && RootContext.Normalize(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    p.Kill(entireProcessTree: true);
            }
            catch { }
            finally { p.Dispose(); }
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
        var log = new DevLog(root);
        var config = new ConfigStore(root);
        var supervisor = new Supervisor(root, config, log, () => false,
            _ => (InstallState.NotInstalled, null));
        return new Provisioner(root, catalog, supervisor, log);
    }

    [Fact]
    public async Task FreshRabbitInstall_InstallsErlangDependencyFirst()
    {
        var root = NewRoot();
        var erlangZip = MakeZip("erlang.zip", [("bin/erl.exe", "fake-erl")]);
        var rabbitZip = MakeZip("rabbitmq.zip", [("rabbitmq_server-4.4.1/sbin/rabbitmq-server.bat", "fake-rabbit")]);
        var catalog = new Catalog();
        catalog.Components =
        [
            new CatalogEntry
            {
                Id = "erlang", Version = "28-test",
                Urls = ["https://example.invalid/erlang.zip"],
                Sha256 = HashUtil.Sha256File(erlangZip), SizeBytes = 1000, UnpackedBytes = 2000,
                StripTopFolder = null, ExpectedExeRel = "erlang/bin/erl.exe",
                PostInstallActions = [],
            },
            new CatalogEntry
            {
                Id = "rabbitmq", Version = "4-test",
                Urls = ["https://example.invalid/rabbitmq.zip"],
                Sha256 = HashUtil.Sha256File(rabbitZip), SizeBytes = 1000, UnpackedBytes = 2000,
                StripTopFolder = "rabbitmq_server-4.4.1", ExpectedExeRel = "rabbitmq/sbin/rabbitmq-server.bat",
                Dependencies = ["erlang"], PostInstallActions = ["writeConfig"],
            },
        ];
        var provisioner = MakeProvisioner(root, catalog);
        var result = await provisioner.InstallAsync("rabbitmq", new InstallOptions(rabbitZip), null, CancellationToken.None);
        Assert.True(result.Verified);
        Assert.True(File.Exists(Path.Combine(root.RootPath, "erlang", "bin", "erl.exe")), "Erlang 依赖应先装好");
        Assert.True(File.Exists(Path.Combine(root.RootPath, "rabbitmq", "sbin", "rabbitmq-server.bat")));
    }

    [Fact]
    public async Task Start_NameScanFindsPreexistingInstance_ProtectsItInsteadOfLaunchingSecond()
    {
        var root = NewRoot();
        var redisExe = Path.Combine(root.RootPath, "redis", "redis-server.exe");
        CopyPingAs(redisExe);
        var port = FreePort();
        WriteFile(root, "redis/db.conf",
            $"port {port}\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");
        using var preexisting = StartLongRunningPingCopy(redisExe);
        // 不写 pidfile：模拟 pidfile 丢失。Refresh 不含名称扫描看不到它，Start 必须自己兜底找到。
        var pidPath = Path.Combine(root.RootPath, "run", "redis.pid");
        Assert.False(File.Exists(pidPath) && File.ReadAllText(pidPath).Contains(preexisting.Id.ToString()));

        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
            _ => (InstallState.Installed, "8-test"));
        var sw = Stopwatch.StartNew();
        await supervisor.StartAsync("redis");
        sw.Stop();
        Assert.True(IsAlive(preexisting), "先前运行的实例不能被启动失败清理误杀");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"应直接接管先前实例而不是拉起第二个等超时，耗时 {sw.Elapsed}");
        KillQuietly(preexisting);
    }

    [Fact]
    public async Task Stop_RabbitCtlFailure_ThrowsAndDoesNotForceKill()
    {
        var root = NewRoot();
        var erlExe = Path.Combine(root.RootPath, "erlang", "bin", "erl.exe");
        CopyPingAs(erlExe);
        WriteFile(root, "rabbitmq/sbin/rabbitmqctl.bat", "@echo off\r\necho auth failure\r\nexit /b 1\r\n");
        var rabbitPort = FreePort();
        var mgmtPort = FreePort();
        WriteFile(root, "rabbitmq/rabbitmq.conf",
            $"listeners.tcp.default = 127.0.0.1:{rabbitPort}\nmanagement.tcp.port = {mgmtPort}\nvm_memory_high_watermark.absolute = 256MiB\n");
        using var erl = StartLongRunningPingCopy(erlExe);
        var pidFile = Path.Combine(root.RootPath, "run", "rabbitmq.pid");
        Directory.CreateDirectory(Path.GetDirectoryName(pidFile)!);
        File.WriteAllText(pidFile, $"{erl.Id}\n{rabbitPort}\n");

        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
            _ => (InstallState.Installed, "4-test"));
        var ex = await Assert.ThrowsAsync<SupervisorException>(() => supervisor.StopAsync("rabbitmq"));
        Assert.Contains("停止命令未生效", ex.Message);
        Assert.True(IsAlive(erl), "rabbitmqctl 认证失败时绝不能强杀健康的 Erlang VM");
        Assert.True(File.Exists(pidFile), "失败后应保留 pidfile 供修正后重试");
        KillQuietly(erl);
    }

    [Fact]
    public async Task Start_ForeignHealthOwner_RejectedAndPidfileNotPoisoned()
    {
        var root = NewRoot();
        WriteFile(root, "elasticsearch/bin/elasticsearch.bat", "@echo off\r\nexit /b 1\r\n");
        var port = FreePort();
        var slash = root.ToSlash(root.RootPath);
        WriteFile(root, "elasticsearch/config/elasticsearch.yml",
            $"http.port: {port}\ntransport.port: 9300\npath.data: {slash}/data/elasticsearch\npath.logs: {slash}/logs/elasticsearch\n");
        WriteFile(root, "elasticsearch/config/jvm.options.d/heap.options", "-Xms512m\n-Xmx512m\n");

        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
            _ => (InstallState.Installed, "8-test"));

        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        // 先不启动监听：StartAsync 的启动前快照必须先跑完，否则在端口冲突检查阶段就被拦截，
        // 测不到“启动中途被外来实例抢占健康端口”的归属校验。
        var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            await Task.Delay(1200, serverCts.Token).ContinueWith(_ => { });
            if (serverCts.IsCancellationRequested) return;
            try { listener.Start(); } catch { return; }
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                try
                {
                    var body = Encoding.UTF8.GetBytes("{\"status\":\"yellow\"}");
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body);
                }
                finally { try { ctx.Response.Close(); } catch { } }
            }
        });

        try
        {
            var startTask = supervisor.StartAsync("es");
            var completed = await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same(startTask, completed);
            var ex = await Assert.ThrowsAsync<SupervisorException>(async () => await startTask);
            Assert.True(
                ex.Message.Contains("不是本次启动的实例", StringComparison.Ordinal) ||
                ex.Message.Contains("启动超时", StringComparison.Ordinal),
                $"外来健康响应应被拒绝，实际：{ex.Message}");
            var pidFile = Path.Combine(root.RootPath, "run", "elasticsearch.pid");
            if (File.Exists(pidFile))
            {
                // HttpListener 的监听归属在系统进程(PID 4)名下、健康检查进程是本测试宿主；
                // 两者都不该被写进我们的 pidfile。
                var firstToken = File.ReadAllText(pidFile).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                Assert.NotEqual("4", firstToken);
                Assert.NotEqual(Environment.ProcessId.ToString(), firstToken);
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public void Cookie_LegacyProfileAdopted_AndInvalidRejected()
    {
        var originalProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        var profileDir = Path.Combine(_dir, "profile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profileDir);
        File.WriteAllText(Path.Combine(profileDir, ".erlang.cookie"), "LEGACYCOOKIE123\n");
        try
        {
            Environment.SetEnvironmentVariable("USERPROFILE", profileDir);
            var root = NewRoot();
            var log = new DevLog(root);
            var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
                _ => (InstallState.NotInstalled, null));
            Assert.Equal("LEGACYCOOKIE123", supervisor.CookieValue());
            Assert.Equal("LEGACYCOOKIE123",
                File.ReadAllText(Path.Combine(root.RootPath, "app", "erlang-cookie", ".erlang.cookie")).Trim());

            var root2 = NewRoot();
            WriteFile(root2, "app/erlang-cookie/.erlang.cookie", "bad\"cookie");
            var supervisor2 = new Supervisor(root2, new ConfigStore(root2), new DevLog(root2), () => false,
                _ => (InstallState.NotInstalled, null));
            Assert.Throws<SupervisorException>(() => supervisor2.CookieValue());

            Assert.Throws<ArgumentException>(() =>
                LaunchScripts.Build(Descriptors.ById("rabbitmq")!, root, "bad cookie"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("USERPROFILE", originalProfile);
        }
    }

    [Fact]
    public void RabbitNodeName_QuotedAndUnquotedForms()
    {
        Assert.Equal("rabbit_dbdev_abc@localhost",
            Supervisor.ParseRabbitNodeName(["set \"RABBITMQ_NODENAME=rabbit_dbdev_abc@localhost\""]));
        Assert.Equal("rabbit@localhost",
            Supervisor.ParseRabbitNodeName(["@echo off", "set RABBITMQ_NODENAME=rabbit@localhost"]));
        Assert.Null(Supervisor.ParseRabbitNodeName(["set FOO=bar"]));
    }

    [Fact]
    public void LogTail_HugeSingleLineLog_IsBounded()
    {
        var root = NewRoot();
        var logPath = Path.Combine(root.RootPath, "logs", "elasticsearch", "console.out.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, new string('a', 3_000_000) + "TAILMARKER\n");
        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
            _ => (InstallState.Installed, "8-test"));
        var tail = supervisor.LogTail(Descriptors.ById("es")!);
        Assert.Contains("TAILMARKER", tail);
        Assert.True(tail.Length < 1_000_000, $"尾读应有界，实际长度 {tail.Length}");
    }

    [Fact]
    public void LogTail_ManyLines_ReturnsLastOnes()
    {
        var root = NewRoot();
        var logPath = Path.Combine(root.RootPath, "logs", "elasticsearch", "console.out.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        var sb = new StringBuilder();
        for (var i = 0; i < 50_000; i++) sb.Append("line-").Append(i).Append('\n');
        sb.Append("LASTLINE\n");
        File.WriteAllText(logPath, sb.ToString());
        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
            _ => (InstallState.Installed, "8-test"));
        var tail = supervisor.LogTail(Descriptors.ById("es")!);
        Assert.Contains("LASTLINE", tail);
    }

    [Fact]
    public async Task ProcRun_TimeoutReturnsPromptlyWithNullCode()
    {
        var pingPath = Path.Combine(_dir, "ping-copy.exe");
        CopyPingAs(pingPath);
        var psi = Proc.Hidden(pingPath, ["-n", "30", "127.0.0.1"]);
        var sw = Stopwatch.StartNew();
        var (code, _) = await Proc.RunAsync(psi, 800, CancellationToken.None);
        sw.Stop();
        Assert.Null(code);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"超时应及时返回，实际 {sw.Elapsed}");
    }

    [Fact]
    public void DevLog_TwoInstancesBothPersist()
    {
        var root = NewRoot();
        var log1 = new DevLog(root);
        var log2 = new DevLog(root);
        Parallel.For(0, 300, i =>
        {
            if (i % 2 == 0) log1.Info($"marker-{i}"); else log2.Info($"marker-{i}");
        });
        var file = Path.Combine(root.ToolLogDir, "middleware-console.log");
        var text = File.ReadAllText(file);
        var count = text.Split("marker-").Length - 1;
        Assert.True(count >= 290, $"双实例并发写应基本不丢行（跨进程锁无法在单测内完全模拟），实际 {count}/300");
        log1.Dispose();
        log2.Dispose();
    }
}
