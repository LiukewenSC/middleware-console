using System.IO.Compression;
using System.Text;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

public class NacosComponentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-nacos-tests-" + Guid.NewGuid().ToString("N"));

    public NacosComponentTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private RootContext Root() => new(_dir);
    private static ComponentDescriptor Nacos() => Descriptors.ById("nacos")!;

    [Fact]
    public void Catalog_HasNacos331_WithMeasuredHashAndDerbySmoke()
    {
        var entry = Catalog.DefaultCatalog().Find("nacos");
        Assert.NotNull(entry);
        Assert.Equal("3.3.1", entry!.Version);
        Assert.Equal("fbbc342f4bb78169b273e4dde5731970ec97d39f8b85b12580895b7cef1cc1b1", entry.Sha256);
        Assert.Equal(234466789, entry.SizeBytes);
        Assert.Equal("nacos", entry.StripTopFolder);
        Assert.Equal("nacos/bin/startup.cmd", entry.ExpectedExeRel);
        Assert.Contains("smokeTest", entry.PostInstallActions);
        Assert.DoesNotContain("mysql", entry.Dependencies);
        Assert.All(entry.Urls, u => u.StartsWith("https://", StringComparison.Ordinal));
    }

    [Fact]
    public void Catalog_LoadOrSeed_MergesMissingNacos_AndKeepsUserEdits()
    {
        var root = Root();
        root.EnsureLayout();
        // 旧 catalog（无 nacos、mysql 版本被用户改过）
        var old = new Catalog();
        old.Components = [new CatalogEntry
        {
            Id = "mysql", Version = "9.9.9", Urls = ["https://example.com/mysql.zip"],
            Sha256 = new string('a', 64), ExpectedExeRel = "mysql/bin/mysqld.exe",
            PostInstallActions = ["writeConfig"],
        }];
        var json = System.Text.Json.JsonSerializer.Serialize(old, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        });
        File.WriteAllText(Catalog.CatalogFile(root), json);

        var loaded = Catalog.LoadOrSeed(root);
        Assert.Contains(loaded.Components, c => c.Id == "nacos");
        Assert.Equal("9.9.9", loaded.Find("mysql")!.Version);
        var rewritten = Catalog.LoadFromFile(Catalog.CatalogFile(root));
        Assert.Contains(rewritten.Components, c => c.Id == "nacos");
        Assert.Equal("9.9.9", rewritten.Find("mysql")!.Version);
    }

    [Fact]
    public void Descriptor_NacosInvariants()
    {
        var d = Nacos();
        Assert.Equal("nacos", Descriptors.Services.Last().Id);
        Assert.Equal("nacos", Descriptors.StartOrder.Last());
        Assert.Equal("nacos", Descriptors.StopOrder.First());
        Assert.Equal("nacos", Descriptors.ResolveTarget("nacos"));
        Assert.Equal("nacos/bin/startup.cmd", d.ExeRel);
        Assert.Equal(VersionProbeKind.JarManifest, d.VersionKind);
        Assert.Equal(HealthKind.NacosHealth, d.HealthKind);
        Assert.Equal(StartKind.NacosLaunchCmd, d.StartKind);
        Assert.Contains("nacos/data", d.PreserveDirsOnRepair);
        Assert.Equal("target/nacos-server.jar", d.CommandLineMarker);
        Assert.Equal("nacos.port", d.PrimaryPortKeyId);
        Assert.Equal("nacos.console-port", d.SecondaryPortKeyId);
        // ConfigFiles 覆盖全部托管键文件
        var files = d.ConfigFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var k in d.ManagedKeys) Assert.Contains(k.FileRel, files);
        Assert.Equal(10, d.ManagedKeys.Count);
    }

    [Fact]
    public void JavaMajorVersion_ParsesCommonFormats()
    {
        Assert.Equal(8, JavaRuntime.ParseMajorVersion("java version \"1.8.0_202\""));
        Assert.Equal(17, JavaRuntime.ParseMajorVersion("openjdk version \"17.0.20.1\" 2026-08-18"));
        Assert.Equal(21, JavaRuntime.ParseMajorVersion("openjdk version \"21.0.13\" 2026-10-20 LTS"));
        Assert.Equal(21, JavaRuntime.ParseMajorVersion("OpenJDK Runtime Environment Temurin-21.0.13+9"));
        Assert.Null(JavaRuntime.ParseMajorVersion("no version here"));
    }

    private string MakeFakeJavaHome(string versionDir, int _)
    {
        var home = Path.Combine(_dir, versionDir);
        Directory.CreateDirectory(Path.Combine(home, "bin"));
        File.WriteAllText(Path.Combine(home, "bin", "java.exe"), "fake");
        return home;
    }

    [Fact]
    public void JavaResolve_HomePriority_AndErrors()
    {
        var home21 = MakeFakeJavaHome("jdk21", 21);
        var (info, error) = JavaRuntime.ResolveInternal(
            k => k == "JAVA_HOME" ? home21 : @"C:\nonexistent",
            _ => (21, "openjdk 21"));
        Assert.Null(error);
        Assert.Equal(21, info!.MajorVersion);
        Assert.Equal(home21, info.JavaHome);

        var (badInfo, badError) = JavaRuntime.ResolveInternal(
            k => k == "JAVA_HOME" ? Path.Combine(_dir, "missing-home") : "",
            _ => (21, ""));
        Assert.Null(badInfo);
        Assert.Contains("JAVA_HOME", badError);

        var (lowInfo, lowError) = JavaRuntime.ResolveInternal(
            k => k == "JAVA_HOME" ? home21 : "",
            _ => (8, "1.8"));
        Assert.Null(lowInfo);
        Assert.Contains("过低", lowError);

        var (noneInfo, noneError) = JavaRuntime.ResolveInternal(
            k => k == "PATH" ? _dir + "empty-path" : null,
            _ => (21, ""));
        Assert.Null(noneInfo);
        Assert.Contains("JAVA_HOME", noneError);
    }

    [Fact]
    public void JarManifestProbe_ReadsImplementationVersion()
    {
        var root = Root();
        var jar = Path.Combine(_dir, "nacos", "target", "nacos-server.jar");
        Directory.CreateDirectory(Path.GetDirectoryName(jar)!);
        using (var z = ZipFile.Open(jar, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("META-INF/MANIFEST.MF");
            using var w = new StreamWriter(e.Open());
            w.Write("Manifest-Version: 1.0\nImplementation-Version: 3.3.1\nSpecification-Version: 3.3\n");
        }
        Assert.Equal("3.3.1", VersionProbe.Probe(Nacos(), root));
    }

    private void WriteNacosConfigs()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "nacos", "conf"));
        File.WriteAllText(Path.Combine(_dir, "nacos", "conf", "application.properties"),
            "# stock comment\n" +
            "nacos.server.main.port=8848\n" +
            "nacos.console.port=8080\n" +
            "nacos.plugin.datasource-dialect.type=derby\n" +
            "nacos.plugin.datasource.db.url.0=jdbc:mysql://127.0.0.1:3306/nacos?characterEncoding=utf8&connectTimeout=1000\n" +
            "nacos.plugin.datasource.db.user=root\n" +
            "nacos.plugin.datasource.db.password=root\n");
        File.WriteAllText(Path.Combine(_dir, "nacos", "conf", "middlewareconsole.ini"),
            "heap.mb=512m\ndb.host=127.0.0.1\ndb.port=3306\ndb.name=nacos\ndb.auto-create=true\n");
    }

    [Fact]
    public void TextKey_SaveValidatesPattern_AndUrlSync()
    {
        var root = Root();
        WriteNacosConfigs();
        // 本工程 MySQL 同为 3306：Nacos 的远程端口键不应触发本地监听端口重复错误。
        Directory.CreateDirectory(Path.Combine(_dir, "mysql"));
        var slash = root.ToSlash(root.RootPath);
        File.WriteAllText(Path.Combine(_dir, "mysql", "my.ini"),
            $"[mysqld]\nbasedir={slash}/mysql\ndatadir={slash}/data/mysql\nport=3306\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\nlog_error={slash}/logs/mysql-error.log\n[client]\nport=3306\n");
        var store = new ConfigStore(root);
        store.Reload();
        Assert.False(store.ErrorsForComponent(Nacos()).Any(),
            string.Join(";", store.ErrorsForComponent(Nacos()).Select(kv => kv.Value)));

        var sidecar = Path.Combine(_dir, "nacos", "conf", "middlewareconsole.ini");
        var before = File.ReadAllText(sidecar);
        Assert.Throws<ArgumentException>(() =>
            store.SaveManagedBatch([("nacos.db.name", 0, "my-db")]));
        Assert.Equal(before, File.ReadAllText(sidecar));

        store.SaveManagedBatch([("nacos.db.name", 0, "mydb"), ("nacos.db.password", 0, "p a s s")]);
        Assert.Equal("mydb", store.GetOption("nacos.db.name"));
        Assert.Equal("p a s s", store.GetOption("nacos.db.password"));

        Assert.True(store.SyncNacosDatabaseConnection("127.0.0.1", 3306, "mydb"));
        Assert.Contains("# stock comment", File.ReadAllText(Path.Combine(_dir, "nacos", "conf", "application.properties")));
        var doc = store.GetDocument("nacos/conf/application.properties", ConfigFormat.Ini)!;
        Assert.True(doc.TryGetValue("nacos.plugin.datasource.db.url.0", out var url));
        Assert.StartsWith("jdbc:mysql://127.0.0.1:3306/mydb?characterEncoding=utf8", url);
    }

    [Fact]
    public void Templates_Nacos_FreshSecretsAndDefaults_RepairKeepsSecrets()
    {
        var root = Root();
        Directory.CreateDirectory(Path.Combine(_dir, "mysql"));
        File.WriteAllText(Path.Combine(_dir, "mysql", "my.ini"), "[mysqld]\nport=3307\n[client]\nport=3307\n");
        Directory.CreateDirectory(Path.Combine(_dir, "nacos", "conf"));
        var props = Path.Combine(_dir, "nacos", "conf", "application.properties");
        File.WriteAllText(props,
            "# stock\nnacos.server.main.port=8848\nnacos.console.port=8080\n" +
            "nacos.core.auth.server.identity.key=\nnacos.core.auth.server.identity.value=\n" +
            "nacos.plugin.auth.nacos.token.secret.key=\n");

        Templates.WriteAll(Nacos(), root, overwrite: true);
        var doc = ConfigDocument.Load(props, ConfigFormat.Ini);
        Assert.True(doc.TryGetValue("nacos.core.auth.server.identity.key", out var idk) && idk.StartsWith("nacos_identity_"));
        Assert.True(doc.TryGetValue("nacos.core.auth.server.identity.value", out var idv) && idv.Length >= 8);
        Assert.True(doc.TryGetValue("nacos.plugin.auth.nacos.token.secret.key", out var tok) && tok.Length >= 32);
        Assert.True(doc.TryGetValue("nacos.plugin.datasource.db.url.0", out var url));
        Assert.Contains("127.0.0.1:3307/nacos?", url);
        Assert.True(doc.TryGetValue("nacos.plugin.datasource-dialect.type", out var st) && st == "derby");
        Assert.True(Directory.Exists(Path.Combine(root.LogsDir, "nacos")));
        var sidecar = File.ReadAllText(Path.Combine(_dir, "nacos", "conf", "middlewareconsole.ini"));
        Assert.Contains("heap.mb=512m", sidecar);
        Assert.Contains("db.auto-create=true", sidecar);
        Assert.Contains("db.host=127.0.0.1", sidecar);
        Assert.Contains("db.port=3307", sidecar);

        // repair：密钥不轮换
        var text = File.ReadAllText(props).Replace(tok, "KEEP-TOKEN-SECRET-VALUE-1234567890");
        File.WriteAllText(props, text);
        Templates.WriteAll(Nacos(), root, overwrite: false);
        var doc2 = ConfigDocument.Load(props, ConfigFormat.Ini);
        Assert.True(doc2.TryGetValue("nacos.plugin.auth.nacos.token.secret.key", out var tok2));
        Assert.Equal("KEEP-TOKEN-SECRET-VALUE-1234567890", tok2);
    }

    [Fact]
    public void LaunchScript_Nacos_Ascii_Standalone_Heap()
    {
        var script = LaunchScripts.Build(Nacos(), Root(), "", @"C:\Java\jdk-21", 512);
        Assert.True(script.All(c => c < 128));
        Assert.Contains("-Xms512m -Xmx512m -Xmn256m", script);
        Assert.Contains("startup.cmd\" -m standalone < NUL", script);
        Assert.Contains("logs\\nacos\\console.out.log", script);
    }

    [Fact]
    public void Ownership_MarkerCommandLine_AndPidFallback()
    {
        var root = Root();
        var d = Nacos();
        var jarCmd = $"\"C:\\Java\\jdk-21\\bin\\java.exe\" -jar \"{_dir}\\nacos\"\\target\\nacos-server.jar nacos.nacos -m standalone";
        Assert.True(Supervisor.IsOurProcess(d, root, null, @"C:\Java\jdk-21\bin\java.exe", "java", false, jarCmd));

        var esCmd = $"\"{_dir}\\elasticsearch\\jdk\\bin\\java.exe\" -jar \"{_dir}\\elasticsearch\\lib\\elasticsearch-8.19.2.jar\"";
        Assert.False(Supervisor.IsOurProcess(d, root, null, Path.Combine(_dir, "elasticsearch", "jdk", "bin", "java.exe"), "java", true, esCmd));

        // 命令行不可读时 pid 文件精确命中兜底
        Assert.True(Supervisor.IsOurProcess(d, root, null, @"C:\Java\jdk-21\bin\java.exe", "java", true, null));
        Assert.False(Supervisor.IsOurProcess(d, root, null, @"C:\Java\jdk-21\bin\java.exe", "java", false, null));
    }

    [Fact]
    public void JdbcUrl_Parsing_AndCreateSql()
    {
        var (host, port, db) = Supervisor.ParseNacosJdbcUrl("jdbc:mysql://127.0.0.1:3307/mydb?characterEncoding=utf8");
        Assert.Equal(("127.0.0.1", 3307, "mydb"), (host, port, db));
        var (_, port2, db2) = Supervisor.ParseNacosJdbcUrl("jdbc:mysql://localhost/nacos");
        Assert.Equal(3306, port2);
        Assert.Equal("nacos", db2);
        Assert.Throws<SupervisorException>(() => Supervisor.ParseNacosJdbcUrl("not-a-url"));
        Assert.Contains("CREATE DATABASE IF NOT EXISTS `mydb`", Supervisor.BuildCreateDatabaseSql("mydb"));
        Assert.Equal(0, Supervisor.ParseMysqlCountOutput("0\r\nmysql: [Warning] Using a password on the command line interface can be insecure.\r\n"));
        Assert.Equal(12, Supervisor.ParseMysqlCountOutput("mysql: [Warning] x\r\n12\r\n"));
        Assert.Null(Supervisor.ParseMysqlCountOutput("mysql: [Warning] only")); 
    }

    [Fact]
    public void CopyDirectory_NestedPreserved()
    {
        var src = Path.Combine(_dir, "src", "data");
        var dst = Path.Combine(_dir, "dst", "data");
        Directory.CreateDirectory(Path.Combine(src, "protocol"));
        File.WriteAllText(Path.Combine(src, "protocol", "a.bin"), "A");
        File.WriteAllText(Path.Combine(src, "top.txt"), "T");
        Provisioner.CopyDirectory(src, dst);
        Assert.Equal("A", File.ReadAllText(Path.Combine(dst, "protocol", "a.bin")));
        Assert.Equal("T", File.ReadAllText(Path.Combine(dst, "top.txt")));
    }

    [Fact]
    public async Task Provisioner_Preflight_BlocksOnBadJava()
    {
        var root = Root();
        root.EnsureLayout();
        var engine = new AppEngine(root);
        var fake = new Provisioner(root, engine.Catalog, engine.Supervisor, engine.Log,
            () => false,
            () => (null, "未找到 Java：请设置环境变量 JAVA_HOME 指向 JDK 17+ 的安装目录（或把 JDK 的 bin 加入 PATH）"));
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            fake.InstallAsync("nacos", new InstallOptions(Path.Combine(_dir, "nonexistent.zip"))));
        Assert.Contains("JAVA_HOME", ex.Message);
    }

    [Fact]
    public void ConnectionInfo_NacosBranches()
    {
        var root = Root();
        root.EnsureLayout();
        Directory.CreateDirectory(Path.Combine(_dir, "nacos", "bin"));
        File.WriteAllText(Path.Combine(_dir, "nacos", "bin", "startup.cmd"), "x");
        WriteNacosConfigs();
        var engine = new AppEngine(root);
        var derby = engine.ConnectionInfo(Nacos());
        Assert.Contains("8848", derby);
        Assert.Contains("Derby", derby);

        engine.Config.SaveManagedBatch([("nacos.storage", 0, "mysql")]);
        var mysql = engine.ConnectionInfo(Nacos());
        Assert.Contains("MySQL 127.0.0.1:3306/nacos", mysql);
        Assert.Contains("移除不删库", mysql);
    }

    [Fact]
    public void CliUsage_MentionsNacos()
    {
        Assert.Contains("nacos", MiddlewareConsole.Cli.CliRunner.Usage);
    }

    [Fact]
    public void Templates_Nacos_RepairBackfillsHostPortFromExistingRemoteUrl()
    {
        var root = Root();
        Directory.CreateDirectory(Path.Combine(_dir, "nacos", "conf"));
        var props = Path.Combine(_dir, "nacos", "conf", "application.properties");
        File.WriteAllText(props,
            "nacos.server.main.port=8848\nnacos.console.port=8080\n" +
            "nacos.plugin.datasource.db.url.0=jdbc:mysql://db.remote.example:3307/remotedb?characterEncoding=utf8&connectTimeout=1000\n" +
            "nacos.plugin.datasource.db.user=svc\nnacos.plugin.datasource.db.password=pw\n" +
            "nacos.core.auth.server.identity.key=k\nnacos.core.auth.server.identity.value=v\n" +
            "nacos.plugin.auth.nacos.token.secret.key=tok\n");
        // 旧 sidecar：没有 host/port/db.name
        File.WriteAllText(Path.Combine(_dir, "nacos", "conf", "middlewareconsole.ini"),
            "heap.mb=512m\ndb.auto-create=true\n");

        Templates.WriteAll(Nacos(), root, overwrite: false);

        var sidecar = File.ReadAllText(Path.Combine(_dir, "nacos", "conf", "middlewareconsole.ini"));
        Assert.Contains("db.host=db.remote.example", sidecar);
        Assert.Contains("db.port=3307", sidecar);
        Assert.Contains("db.name=remotedb", sidecar);
        var doc = ConfigDocument.Load(props, ConfigFormat.Ini);
        Assert.True(doc.TryGetValue("nacos.plugin.datasource.db.url.0", out var url));
        Assert.StartsWith("jdbc:mysql://db.remote.example:3307/remotedb?", url);
    }

    [Fact]
    public async Task SaveConfig_RemoteHostPortSyncsJdbcUrl()
    {
        var root = Root();
        root.EnsureLayout();
        Directory.CreateDirectory(Path.Combine(_dir, "nacos", "bin"));
        File.WriteAllText(Path.Combine(_dir, "nacos", "bin", "startup.cmd"), "x");
        WriteNacosConfigs();
        var engine = new AppEngine(root);

        await engine.SaveConfigAsync(
            [("nacos.storage", 0, "mysql"), ("nacos.db.host", 0, "db.example.com"), ("nacos.db.port", 3307, null), ("nacos.db.name", 0, "remotedb")],
            restartAffected: false);

        var doc = engine.Config.GetDocument("nacos/conf/application.properties", ConfigFormat.Ini)!;
        Assert.True(doc.TryGetValue("nacos.plugin.datasource.db.url.0", out var url));
        Assert.StartsWith("jdbc:mysql://db.example.com:3307/remotedb?characterEncoding=utf8&connectTimeout=1000", url);
        Assert.Equal("db.example.com", engine.Config.GetOption("nacos.db.host"));
        Assert.Equal(3307, engine.Config.GetNumeric("nacos.db.port"));
        Assert.Contains("db.example.com:3307/remotedb", engine.ConnectionInfo(Nacos()));
    }
}
