using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

/// <summary>全局检查第 3 批：遗留根归属、AppState 嗅探、只读门、跨进程门按根隔离、保存持门。</summary>
public class GlobalCheckBatch3Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-gc3-" + Guid.NewGuid().ToString("N"));

    public GlobalCheckBatch3Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            var prefix = RootContext.Normalize(_dir) + "\\";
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
        catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }

    private RootContext NewRoot(string name = "root")
    {
        var root = new RootContext(Path.Combine(_dir, name + "-" + Guid.NewGuid().ToString("N")));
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

    [Fact]
    public void LegacyRoot_OwnershipMatching()
    {
        var root = new RootContext(Path.Combine(_dir, "newroot"));
        var legacy = Path.Combine(_dir, "oldroot");
        var redis = Descriptors.ById("redis")!;
        Assert.True(Supervisor.IsOurProcess(redis, root, legacy,
            Path.Combine(legacy, "redis", "redis-server.exe"), "redis-server", false));
        Assert.False(Supervisor.IsOurProcess(redis, root, legacy,
            Path.Combine(legacy, "redis2", "redis-server.exe"), "redis-server", false));
        Assert.False(Supervisor.IsOurProcess(redis, root, legacy,
            Path.Combine(_dir, "elsewhere", "redis", "redis-server.exe"), "redis-server", false));
        Assert.False(Supervisor.IsOurProcess(redis, root, null,
            Path.Combine(legacy, "redis", "redis-server.exe"), "redis-server", false));
    }

    private static Process StartPingCopy(string exePath)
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

    [Fact]
    public async Task LegacyRoot_RunningProcessVisibleAndStoppableFromNewRoot()
    {
        var newRoot = NewRoot("new");
        var legacyRootPath = Path.Combine(_dir, "legacy-" + Guid.NewGuid().ToString("N"));
        var legacyExe = Path.Combine(legacyRootPath, "redis", "redis-server.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyExe)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), legacyExe);
        var port = FreePort();
        WriteFile(newRoot, "redis/db.conf", $"port {port}\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");

        using var proc = StartPingCopy(legacyExe);
        var pidFile = Path.Combine(newRoot.RootPath, "run", "redis.pid");
        File.WriteAllText(pidFile, $"{proc.Id}\n{port}\n");

        var log = new DevLog(newRoot);
        var supervisor = new Supervisor(newRoot, new ConfigStore(newRoot), log, () => false,
            _ => (InstallState.Installed, "8-test"))
        {
            LegacyRootPath = legacyRootPath,
        };
        var snap = supervisor.SnapshotOf("redis");
        Assert.Equal(RuntimeState.Running, snap.Runtime);

        await supervisor.StopAsync("redis");
        Assert.True(proc.HasExited, "新根的 Stop 必须能停掉旧根下运行的自有进程（防搬家死锁）");
    }

    [Fact]
    public void AppState_FutureSchemaWithBrokenStructure_IsProtected()
    {
        var root = NewRoot();
        var path = AppState.StateFile(root);
        var content = "{\"schema\":99,\"components\":\"not-a-dictionary\"}";
        File.WriteAllText(path, content);
        var state = AppState.Load(root);
        Assert.True(state.SchemaTooNew);
        Assert.Equal(99, state.Schema);

        var engine = new AppEngine(root);
        Assert.True(engine.ReadOnly);
        Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public void AppState_CorruptFile_BackupKept()
    {
        var root = NewRoot();
        var path = AppState.StateFile(root);
        File.WriteAllText(path, "this is not json {{{");
        var state = AppState.Load(root);
        Assert.True(state.IsCorrupt);
        Assert.True(File.Exists(path + ".corrupt.bak"));
        Assert.Equal("this is not json {{{", File.ReadAllText(path + ".corrupt.bak"));
    }

    [Fact]
    public async Task Provisioner_ReadOnlyGuardBlocksInstallAndRemove()
    {
        var root = NewRoot();
        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => true,
            _ => (InstallState.NotInstalled, null));
        var provisioner = new Provisioner(root, Catalog.DefaultCatalog(), supervisor, log, () => true);

        var installEx = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(), null, CancellationToken.None));
        Assert.Contains("只读模式", installEx.Message);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "redis")));

        var removeEx = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.RemoveAsync("redis", false, false, CancellationToken.None));
        Assert.Contains("只读模式", removeEx.Message);
    }

    [Fact]
    public void CrossProcessGate_RootsAreIsolated_AndDoubleExitSafe()
    {
        var rootA = NewRoot("a");
        var rootB = NewRoot("b");
        Assert.True(CrossProcessGate.TryEnterComponent(rootA.RootPath, "redis"));
        try
        {
            // 同根再入失败，不同根互不阻塞
            Assert.False(CrossProcessGate.TryEnterComponent(rootA.RootPath, "redis"));
            Assert.True(CrossProcessGate.TryEnterComponent(rootB.RootPath, "redis"));
            CrossProcessGate.ExitComponent(rootB.RootPath, "redis");
        }
        finally
        {
            CrossProcessGate.ExitComponent(rootA.RootPath, "redis");
        }
        // 配对错误多释放一次不应抛异常掩盖真实结果
        CrossProcessGate.ExitComponent(rootA.RootPath, "redis");
        Assert.True(CrossProcessGate.TryEnterComponent(rootA.RootPath, "redis"));
        CrossProcessGate.ExitComponent(rootA.RootPath, "redis");
    }

    [Fact]
    public async Task SaveConfig_WhenComponentGateHeldByAnotherProcess_RejectsWithoutWriting()
    {
        var root = NewRoot();
        WriteFile(root, "redis/db.conf", "port 6379\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");
        var engine = new AppEngine(root);
        var path = Path.Combine(root.RootPath, "redis", "db.conf");
        var before = File.ReadAllText(path);

        Assert.True(CrossProcessGate.TryEnterComponent(root.RootPath, "redis"));
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.SaveConfigAsync([("redis.maxmemory", 256, null)], restartAffected: false));
            Assert.Contains("另一个进程操作", ex.Message);
        }
        finally
        {
            CrossProcessGate.ExitComponent(root.RootPath, "redis");
        }
        Assert.Equal(before, File.ReadAllText(path));

        await engine.SaveConfigAsync([("redis.maxmemory", 256, null)], restartAffected: false);
        Assert.Contains("maxmemory 256mb", File.ReadAllText(path));
    }
}
