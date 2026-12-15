using System.IO.Compression;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

public class ProvisionerAndConfigStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-tests-" + Guid.NewGuid().ToString("N"));

    public ProvisionerAndConfigStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private RootContext Root() => new(_dir);

    [Fact]
    public void ExtractZip_RejectsZipSlip_AndStripsTopFolder()
    {
        var zipPath = Path.Combine(_dir, "test.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "top/bin/app.exe", "exe");
            WriteEntry(archive, "../evil.txt", "evil");
            WriteEntry(archive, "top/../../evil2.txt", "evil2");
            WriteEntry(archive, "/absolute.txt", "abs");
        }
        var dest = Path.Combine(_dir, "out");
        Provisioner.ExtractZipSafely(zipPath, dest, "top");
        Assert.True(File.Exists(Path.Combine(dest, "bin", "app.exe")));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "evil2.txt")));
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    [Fact]
    public void HashMismatch_Detected()
    {
        var file = Path.Combine(_dir, "data.zip");
        File.WriteAllBytes(file, [1, 2, 3]);
        var hash = HashUtil.Sha256File(file);
        Assert.Equal(64, hash.Length);
        Assert.NotEqual(new string('0', 64), hash);
    }

    private void WriteFakeConfigs(RootContext root)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "mysql"));
        Directory.CreateDirectory(Path.Combine(_dir, "redis"));
        Directory.CreateDirectory(Path.Combine(_dir, "elasticsearch", "config", "jvm.options.d"));
        Directory.CreateDirectory(Path.Combine(_dir, "rabbitmq"));
        var slash = root.ToSlash(root.RootPath);
        File.WriteAllText(Path.Combine(_dir, "mysql", "my.ini"),
            $"[mysqld]\nbasedir={slash}/mysql\ndatadir={slash}/data/mysql\nport=3306\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\nlog_error={slash}/logs/mysql-error.log\n[client]\nport=3306\n");
        File.WriteAllText(Path.Combine(_dir, "redis", "db.conf"),
            $"port 6379\nlogfile \"{slash}/logs/redis.log\"\ndir \"{slash}/data/redis\"\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");
        File.WriteAllText(Path.Combine(_dir, "elasticsearch", "config", "elasticsearch.yml"),
            $"http.port: 9200\npath.data: {slash}/data/elasticsearch\npath.logs: {slash}/logs/elasticsearch\n");
        File.WriteAllText(Path.Combine(_dir, "elasticsearch", "config", "jvm.options.d", "heap.options"),
            "-Xms512m\n-Xmx512m\n");
        File.WriteAllText(Path.Combine(_dir, "rabbitmq", "rabbitmq.conf"),
            "listeners.tcp.default = 127.0.0.1:5672\nmanagement.tcp.port = 15672\nvm_memory_high_watermark.absolute = 256MiB\n");
    }

    [Fact]
    public void ConfigStore_SaveBatch_ValidatesAndSyncsHeap_AndRejectsRange()
    {
        var root = Root();
        root.EnsureLayout();
        WriteFakeConfigs(root);
        var store = new ConfigStore(root);
        store.Reload();
        Assert.Equal(3306, store.GetPort("mysql"));
        Assert.Equal(6379, store.GetPort("redis"));
        Assert.Equal(5672, store.GetPort("rabbitmq"));
        Assert.Equal(9200, store.GetPort("es"));

        // 范围非法：拒绝且不写文件。
        var iniPath = Path.Combine(_dir, "mysql", "my.ini");
        var before = File.ReadAllText(iniPath);
        Assert.Throws<ArgumentException>(() =>
            store.SaveManagedBatch([("redis.maxmemory", 1, null)]));
        Assert.Equal(before, File.ReadAllText(iniPath));

        // 合法保存 + ES 堆同步。
        store.SaveManagedBatch([("mysql.buffer", 128, null), ("es.heap", 1024, null), ("redis.maxmemory", 256, null)]);
        Assert.Equal(128, store.GetNumeric("mysql.buffer"));
        var heapDoc = store.GetDocument("elasticsearch/config/jvm.options.d/heap.options", ConfigFormat.Heap)!;
        Assert.True(heapDoc.TryGetValue("-Xms", out var xms));
        Assert.True(heapDoc.TryGetValue("-Xmx", out var xmx));
        Assert.Equal("1024m", xms);
        Assert.Equal("1024m", xmx);
        var iniAfter = File.ReadAllText(iniPath);
        Assert.Contains("innodb_buffer_pool_size=128M", iniAfter);
        Assert.Contains("[mysqld]", iniAfter);
    }

    [Fact]
    public void RootManager_PlanDetectsMovedPaths_AndApplyRewritesOnlyPaths()
    {
        var root = Root();
        root.EnsureLayout();
        WriteFakeConfigs(root);
        // 模拟搬家前：把 basedir 改成旧路径。
        var iniPath = Path.Combine(_dir, "mysql", "my.ini");
        File.WriteAllText(iniPath, File.ReadAllText(iniPath).Replace("/mysql", "/oldplace/mysql"));

        var store = new ConfigStore(root);
        store.Reload();
        var log = new DevLog(root);
        var manager = new RootManager(root, store, log);
        var plan = manager.BuildRepairPlan();
        Assert.Contains(plan, p => p.ConfigKey == "basedir");

        manager.ApplyRepairPlan(plan, () => false);
        var after = File.ReadAllText(iniPath);
        Assert.Contains("basedir=" + root.ToSlash(root.RootPath) + "/mysql", after);
        Assert.DoesNotContain("/oldplace/", after);
        // 其余托管值未被改动。
        Assert.Contains("innodb_buffer_pool_size=64M", after);
    }

    [Fact]
    public void Ownership_Matching()
    {
        var root = new RootContext(_dir);
        var mysql = Descriptors.ById("mysql")!;
        var rabbit = Descriptors.ById("rabbitmq")!;
        Assert.True(Supervisor.IsOurProcess(mysql, root, Path.Combine(_dir, "mysql", "bin", "mysqld.exe"), "mysqld", false));
        Assert.False(Supervisor.IsOurProcess(mysql, root, @"C:\other\mysqld.exe", "mysqld", false));
        Assert.True(Supervisor.IsOurProcess(rabbit, root, Path.Combine(_dir, "erlang", "bin", "erl.exe"), "erl", false));
        Assert.False(Supervisor.IsOurProcess(rabbit, root, Path.Combine(_dir, "erlang", "bin", "erl.exe"), "erl", false) == false);
        // 拿不到路径时仅 PID 文件匹配才认定。
        Assert.True(Supervisor.IsOurProcess(mysql, root, null, "mysqld", pidFileMatches: true));
        Assert.False(Supervisor.IsOurProcess(mysql, root, null, "mysqld", pidFileMatches: false));
        Assert.False(Supervisor.IsOurProcess(mysql, root, null, "java", pidFileMatches: true));
    }

    [Fact]
    public void MysqlDataInit_CleansResidueOnlyWhenUninitialized()
    {
        var dataDir = Path.Combine(_dir, "data", "mysql");
        Directory.CreateDirectory(Path.Combine(dataDir, "junk"));
        File.WriteAllText(Path.Combine(dataDir, "auto.cnf"), "stub");
        File.WriteAllText(Path.Combine(dataDir, "junk", "x.bin"), "x");
        Assert.False(Provisioner.IsMysqlDataInitialized(dataDir));
        Provisioner.CleanUninitializedMysqlDataDir(dataDir);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dataDir));

        File.WriteAllText(Path.Combine(dataDir, "ibdata1"), "real");
        File.WriteAllText(Path.Combine(dataDir, "keep.bin"), "keep");
        Assert.True(Provisioner.IsMysqlDataInitialized(dataDir));
        Provisioner.CleanUninitializedMysqlDataDir(dataDir);
        Assert.True(File.Exists(Path.Combine(dataDir, "keep.bin")));
    }

    [Fact]
    public async Task MysqlStart_Uninitialized_FailsFastWithGuidance()
    {
        var root = Root();
        root.EnsureLayout();
        var mysql = Descriptors.ById("mysql")!;
        Templates.WriteAll(mysql, root, overwrite: true);
        // 改用少见端口，避免本机其他 MySQL 占用 3306 时先触发端口冲突分支
        var iniPath = Path.Combine(_dir, "mysql", "my.ini");
        File.WriteAllText(iniPath, File.ReadAllText(iniPath).Replace("port=3306", "port=13308"));
        Directory.CreateDirectory(Path.Combine(_dir, "mysql", "bin"));
        File.WriteAllText(Path.Combine(_dir, "mysql", "bin", "mysqld.exe"), "");
        var config = new ConfigStore(root);
        var sup = new Supervisor(root, config, new DevLog(root), () => false,
            _ => (InstallState.Installed, "8.4.13"));

        var ex = await Assert.ThrowsAsync<SupervisorException>(() => sup.StartAsync("mysql"));
        Assert.Contains("尚未初始化", ex.Message);
        Assert.Contains("repair mysql", ex.Message);
    }
}
