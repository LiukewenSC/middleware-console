using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MiddlewareConsole.Cli;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

/// <summary>全局检查第 1 批：Catalog/配置重复键/端口同步/编码/CLI 等回归。</summary>
public class GlobalCheckBatch1Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-gc1-" + Guid.NewGuid().ToString("N"));

    public GlobalCheckBatch1Tests() => Directory.CreateDirectory(_dir);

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

    private static Catalog OneEntryCatalog(Action<CatalogEntry> mutate)
    {
        var e = new CatalogEntry
        {
            Id = "redis", Version = "1.0",
            Urls = ["https://example.invalid/redis.zip"],
            Sha256 = new string('a', 64),
            SizeBytes = 1000, UnpackedBytes = 2000,
            ExpectedExeRel = "redis/redis-server.exe",
            PostInstallActions = [],
        };
        mutate(e);
        return new Catalog { Components = [e] };
    }

    [Theory]
    [InlineData("null-sha")]
    [InlineData("slash-url")]
    [InlineData("negative-size")]
    [InlineData("bad-id")]
    [InlineData("exe-traversal")]
    [InlineData("self-dep")]
    public void Catalog_MutationsRejected(string kind)
    {
        var catalog = kind switch
        {
            "null-sha" => OneEntryCatalog(e => e.Sha256 = null!),
            "slash-url" => OneEntryCatalog(e => e.Urls = ["https://example.invalid/"]),
            "negative-size" => OneEntryCatalog(e => e.SizeBytes = -1),
            "bad-id" => OneEntryCatalog(e => e.Id = "../evil"),
            "exe-traversal" => OneEntryCatalog(e => e.ExpectedExeRel = "../../x.exe"),
            "self-dep" => OneEntryCatalog(e => e.Dependencies = ["redis"]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var ex = Assert.Throws<InvalidOperationException>(() => catalog.Validate());
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void DuplicateManagedKey_InconsistentValues_Error_And_SaveUnifies()
    {
        var root = NewRoot();
        WriteFile(root, "redis/db.conf",
            "port 6379\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\nmaxmemory 512mb\n");
        var store = new ConfigStore(root);
        store.Reload();
        Assert.True(store.Errors.ContainsKey("redis.maxmemory"),
            "同作用域不一致重复键应报错：" + string.Join(";", store.Errors.Select(kv => kv.Key + "=" + kv.Value)));

        store.SaveManagedBatch([("redis.maxmemory", 256, null)]);
        var text = File.ReadAllText(Path.Combine(root.RootPath, "redis", "db.conf"));
        Assert.Equal(2, text.Split("maxmemory 256mb").Length - 1);
        store.Reload();
        Assert.False(store.Errors.ContainsKey("redis.maxmemory"));
    }

    [Fact]
    public void MysqlPort_MissingSection_Error_And_SaveBackfills()
    {
        var root = NewRoot();
        WriteFile(root, "mysql/my.ini",
            "[mysqld]\nport=3306\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\n");
        var store = new ConfigStore(root);
        store.Reload();
        Assert.True(store.Errors.ContainsKey("mysql.port"),
            "缺 [client] port 应报错：" + string.Join(";", store.Errors.Select(kv => kv.Key)));

        store.SaveManagedBatch([("mysql.port", 3307, null)]);
        var text = File.ReadAllText(Path.Combine(root.RootPath, "mysql", "my.ini"));
        Assert.Contains("[client]", text);
        Assert.Contains("port=3307", text);
        store.Reload();
        Assert.False(store.Errors.ContainsKey("mysql.port"));
    }

    [Theory]
    [InlineData("-Xms512m\n-Xmx1024m\n")]
    [InlineData("-Xms512m\n")]
    public void EsHeapSyncMismatch_ReportedOnReload(string heap)
    {
        var root = NewRoot();
        WriteFile(root, "elasticsearch/config/jvm.options.d/heap.options", heap);
        WriteFile(root, "elasticsearch/config/elasticsearch.yml", "http.port: 9200\n");
        var store = new ConfigStore(root);
        store.Reload();
        Assert.True(store.Errors.ContainsKey("es.heap"),
            "ES 同步键不一致/缺失应报错：" + string.Join(";", store.Errors.Select(kv => kv.Key + "=" + kv.Value)));
    }

    [Fact]
    public void NonIntegerManagedValue_RejectedAndFileUnchanged()
    {
        var root = NewRoot();
        var path = Path.Combine(root.RootPath, "mysql", "my.ini");
        WriteFile(root, "mysql/my.ini",
            "[mysqld]\nport=3306\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\n[client]\nport=3306\n");
        var before = File.ReadAllText(path);
        var store = new ConfigStore(root);
        store.Reload();
        Assert.Throws<ArgumentException>(() => store.SaveManagedBatch([("mysql.buffer", 128.5, null)]));
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void RedisPolicy_NewStrategiesAndCaseCanonicalized()
    {
        var root = NewRoot();
        WriteFile(root, "redis/db.conf",
            "port 6379\nmaxmemory 128mb\nmaxmemory-policy allkeys-lfu\n");
        var store = new ConfigStore(root);
        store.Reload();
        Assert.False(store.Errors.ContainsKey("redis.policy"),
            "allkeys-lfu 是合法 Redis 策略，不应拦启动：" + store.Errors.GetValueOrDefault("redis.policy"));

        store.SaveManagedBatch([("redis.policy", 0, "ALLKEYS-LFU")]);
        var text = File.ReadAllText(Path.Combine(root.RootPath, "redis", "db.conf"));
        Assert.Contains("maxmemory-policy allkeys-lfu", text);
    }

    [Fact]
    public void NonUtf8File_Latin1RoundTripIsLossless()
    {
        var head = Encoding.ASCII.GetBytes("port=3306\ninnodb_buffer_pool_size=64M\n# comment cafe ");
        var tail = new byte[] { 0xE9, 0xFF, (byte)'\n' };
        var bytes = head.Concat(tail).ToArray();
        var doc = ConfigDocument.ParseBytes(bytes, ConfigFormat.Ini);
        Assert.Equal(bytes, doc.ToBytes());

        doc.SetValue("port", "3307");
        var after = doc.ToBytes();
        Assert.True(after.Contains((byte)0xE9));
        Assert.True(after.Contains((byte)0xFF));
        Assert.Contains("3307", Encoding.Latin1.GetString(after));
    }

    [Fact]
    public void TrailingBlankLines_Preserved()
    {
        var doc = ConfigDocument.ParseBytes(
            Encoding.ASCII.GetBytes("port=3306\n\n\n"), ConfigFormat.Ini);
        Assert.Equal(3, doc.TrailingNewlines);
        doc.SetValue("innodb_buffer_pool_size", "64M");
        var text = Encoding.ASCII.GetString(doc.ToBytes());
        Assert.True(text.EndsWith("\n\n\n"), $"尾随空行丢失，实际尾部：{Convert.ToHexString(Encoding.ASCII.GetBytes(text[^Math.Min(10, text.Length)..]))}");
    }

    [Fact]
    public void KeyMatching_PerFormatSemantics()
    {
        // Redis 指令不区分大小写
        var redis = ConfigDocument.ParseBytes(
            Encoding.ASCII.GetBytes("PORT 6379\nMAXMEMORY 128mb\n"), ConfigFormat.Redis);
        Assert.True(redis.TryGetValue("port", out var p) && p == "6379");
        Assert.True(redis.TryGetValue("maxmemory", out var m) && m == "128mb");

        // YAML 大小写敏感：HTTP.PORT 不是 http.port
        var yaml = ConfigDocument.ParseBytes(
            Encoding.ASCII.GetBytes("HTTP.PORT: 9200\n"), ConfigFormat.Yaml);
        Assert.False(yaml.TryGetValue("http.port", out _));

        // MySQL INI -/_ 互换且只改原行
        var ini = ConfigDocument.ParseBytes(
            Encoding.ASCII.GetBytes("[mysqld]\ninnodb-buffer-pool-size=64M\n"), ConfigFormat.Ini);
        Assert.True(ini.TryGetValue("innodb_buffer_pool_size", out var v, "mysqld") && v == "64M");
        ini.SetValue("innodb_buffer_pool_size", "128M", allOccurrences: true, section: "mysqld");
        var text = Encoding.ASCII.GetString(ini.ToBytes());
        Assert.Contains("innodb-buffer-pool-size=128M", text);
        Assert.DoesNotContain("innodb_buffer_pool_size", text);
    }

    [Fact]
    public void ReservedAndDuplicatePorts_ReportedOnReload()
    {
        var root = NewRoot();
        WriteFile(root, "redis/db.conf", "port 9300\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");
        WriteFile(root, "mysql/my.ini",
            "[mysqld]\nport=3306\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\n[client]\nport=3306\n");
        var store = new ConfigStore(root);
        store.Reload();
        Assert.True(store.Errors.ContainsKey("redis.port"),
            "9300 保留端口应报错：" + string.Join(";", store.Errors.Select(kv => kv.Key + "=" + kv.Value)));

        WriteFile(root, "redis/db.conf", "port 3306\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");
        store.Reload();
        Assert.True(store.Errors.ContainsKey("redis.port") && store.Errors.ContainsKey("mysql.port"),
            "跨组件同端口应双边报错：" + string.Join(";", store.Errors.Select(kv => kv.Key)));
    }

    [Fact]
    public void HostPortSave_PreservesConfiguredBindHost()
    {
        var root = NewRoot();
        WriteFile(root, "rabbitmq/rabbitmq.conf",
            "listeners.tcp.default = 0.0.0.0:5672\nmanagement.tcp.port = 15672\nvm_memory_high_watermark.absolute = 256MiB\n");
        var store = new ConfigStore(root);
        store.Reload();
        store.SaveManagedBatch([("rabbitmq.port", 5673, null)]);
        var text = File.ReadAllText(Path.Combine(root.RootPath, "rabbitmq", "rabbitmq.conf"));
        Assert.Contains("0.0.0.0:5673", text);
    }

    [Fact]
    public void BatchSave_PartialFailure_DoesNotMutateOtherFileOrCache()
    {
        var root = NewRoot();
        WriteFile(root, "elasticsearch/config/jvm.options.d/heap.options", "-Xms512m\n-Xmx512m\n");
        // elasticsearch.yml 做成目录：应用阶段第二个文件加载必失败
        Directory.CreateDirectory(Path.Combine(root.RootPath, "elasticsearch", "config", "elasticsearch.yml"));
        var heapPath = Path.Combine(root.RootPath, "elasticsearch", "config", "jvm.options.d", "heap.options");
        var before = File.ReadAllBytes(heapPath);
        var store = new ConfigStore(root);
        store.Reload();
        Assert.ThrowsAny<Exception>(() => store.SaveManagedBatch(
            [("es.heap", 1024, null), ("es.port", 9201, null)]));
        Assert.Equal(before, File.ReadAllBytes(heapPath));
        Assert.Equal("512m", store.GetRaw("es.heap"));
    }

    [Fact]
    public void RootContext_DiskRootNotTrimmedToRelative()
    {
        var root = new RootContext(@"C:\");
        Assert.Equal(@"C:\", root.RootPath);
        Assert.Equal(@"C:\app", root.Combine("app"));
    }

    [Fact]
    public void PickOwnedCandidate_PrefersListenerOwner()
    {
        Assert.Equal(22, Supervisor.PickOwnedCandidate([11, 22], pid => pid == 22));
        Assert.Equal(11, Supervisor.PickOwnedCandidate([11, 22], _ => false));
    }

    [Fact]
    public void TcpTable_SeesIpv4LoopbackListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.True(TcpTable.GetListeners().ContainsKey(port), $"IPv4 监听端口 {port} 未出现在监听表中");
        }
        finally { listener.Stop(); }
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

    private static Catalog FakeCatalog(string id, string exeRel, string sha, string[] actions, string? strip = "top")
    {
        var catalog = new Catalog();
        catalog.Components =
        [
            new CatalogEntry
            {
                Id = id, Version = "0-test",
                Urls = ["https://example.invalid/pkg.zip"],
                Sha256 = sha, SizeBytes = 1000, UnpackedBytes = 2000,
                StripTopFolder = strip, ExpectedExeRel = exeRel,
                PostInstallActions = actions,
            },
        ];
        return catalog;
    }

    [Fact]
    public async Task FreshInstall_IntoLeftoverDir_FailsInPreflightWithClearMessage()
    {
        var root = NewRoot();
        WriteFile(root, "redis/old.txt", "leftover");
        var zip = MakeZip("redis.zip", [("top/redis-server.exe", "fake")]);
        var provisioner = MakeProvisioner(root, FakeCatalog("redis", "redis/redis-server.exe", HashUtil.Sha256File(zip), ["writeConfig"]));
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None));
        Assert.Contains("残留目录", ex.Message);
        Assert.True(File.Exists(Path.Combine(root.RootPath, "redis", "old.txt")));
        Assert.False(File.Exists(Path.Combine(root.RootPath, "redis", "redis-server.exe")));
    }

    [Fact]
    public async Task PostMoveFailure_RegistersNeedsRepairPartial()
    {
        var root = NewRoot();
        var zip = MakeZip("redis2.zip", [("top/redis-server.exe", "fake")]);
        var provisioner = MakeProvisioner(root, FakeCatalog("redis", "redis/redis-server.exe", HashUtil.Sha256File(zip), ["writeConfig", "bogusAction"]));
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None));
        Assert.Contains("未知安装动作", ex.Message);
        Assert.NotNull(ex.Partial);
        Assert.True(ex.Partial!.NeedsRepair);
        Assert.False(ex.Partial.Verified);
    }

    [Fact]
    public async Task FreshErlangInstall_DoesNotThrowSnapshotError()
    {
        var root = NewRoot();
        var zip = MakeZip("erlang.zip", [("bin/erl.exe", "fake")]);
        var provisioner = MakeProvisioner(root, FakeCatalog("erlang", "erlang/bin/erl.exe", HashUtil.Sha256File(zip), [], strip: null));
        var result = await provisioner.InstallAsync("erlang", new InstallOptions(zip), null, CancellationToken.None);
        Assert.True(result.Verified);
        Assert.True(File.Exists(Path.Combine(root.RootPath, "erlang", "bin", "erl.exe")));
    }

    [Fact]
    public void SnapshotOf_ErlangSynthesizesInsteadOfThrowing()
    {
        var root = NewRoot();
        var log = new DevLog(root);
        var supervisor = new Supervisor(root, new ConfigStore(root), log, () => false,
            _ => (InstallState.NotInstalled, null));
        var snap = supervisor.SnapshotOf("erlang");
        Assert.Equal(RuntimeState.Stopped, snap.Runtime);
    }

    [Fact]
    public async Task Cli_MissingFileValueRejected_AndErlangLifecycleRejected()
    {
        var root = NewRoot();
        var engine = new AppEngine(root);
        Assert.Equal(1, await CliRunner.RunAsync(engine, ["install", "redis", "--file"]));
        Assert.Equal(1, await CliRunner.RunAsync(engine, ["install", "redis", "--file="]));
        Assert.Equal(1, await CliRunner.RunAsync(engine, ["start", "erlang"]));
        Assert.Equal(1, await CliRunner.RunAsync(engine, ["install", "redis", "--bogus"]));
    }

    [Fact]
    public async Task Cli_RemoveAcceptsRabbitAlias()
    {
        var root = NewRoot();
        WriteFile(root, "rabbitmq/sbin/rabbitmq-server.bat", "@echo off\r\n");
        var engine = new AppEngine(root);
        var code = await CliRunner.RunAsync(engine, ["remove", "rabbit"]);
        Assert.Equal(0, code);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "rabbitmq")));
    }

    [Fact]
    public void ExternalStateFix_ReloadClearsReadOnly()
    {
        var root = NewRoot();
        var statePath = AppState.StateFile(root);
        File.WriteAllText(statePath, "{\"schema\":99,\"rootPath\":null,\"components\":{}}");
        var engine = new AppEngine(root);
        Assert.True(engine.ReadOnly);

        var valid = $"{{\"schema\":1,\"rootPath\":\"{root.RootPath.Replace("\\", "\\\\")}\",\"components\":{{}}}}";
        File.WriteAllText(statePath, valid);
        engine.RefreshInstallStateIfChanged();
        Assert.False(engine.ReadOnly);
    }
}
