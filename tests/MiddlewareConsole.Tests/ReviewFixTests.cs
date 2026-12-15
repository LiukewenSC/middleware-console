using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MiddlewareConsole.Cli;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

public class ReviewFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-review-" + Guid.NewGuid().ToString("N"));

    public ReviewFixTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static List<int> UniqueFreePorts(int count)
    {
        var ports = new List<int>();
        var holders = new List<TcpListener>();
        try
        {
            while (ports.Count < count)
            {
                var l = new TcpListener(IPAddress.Loopback, 0);
                l.Start();
                holders.Add(l);
                var port = ((IPEndPoint)l.LocalEndpoint).Port;
                if (!ports.Contains(port)) ports.Add(port);
            }
        }
        finally
        {
            foreach (var l in holders) l.Stop();
        }
        return ports;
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

    private static void CopyPingAs(string destPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), destPath, overwrite: true);
    }

    private static bool WaitUntil(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return true;
            Thread.Sleep(100);
        }
        return predicate();
    }

    private static void KillUnderRoot(RootContext root)
    {
        var prefix = RootContext.Normalize(root.RootPath) + "\\";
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

    private void WriteFakeConfigs(RootContext root, int mysqlPort, int redisPort, int rabbitPort,
        int rabbitMgmtPort, int esPort)
    {
        Directory.CreateDirectory(Path.Combine(root.RootPath, "mysql"));
        Directory.CreateDirectory(Path.Combine(root.RootPath, "redis"));
        Directory.CreateDirectory(Path.Combine(root.RootPath, "rabbitmq"));
        Directory.CreateDirectory(Path.Combine(root.RootPath, "elasticsearch", "config", "jvm.options.d"));
        var slash = root.ToSlash(root.RootPath);
        File.WriteAllText(Path.Combine(root.RootPath, "mysql", "my.ini"),
            $"[mysqld]\nbasedir={slash}/mysql\ndatadir={slash}/data/mysql\nport={mysqlPort}\ninnodb_buffer_pool_size=64M\nperformance_schema=OFF\nlog_error={slash}/logs/mysql-error.log\n[client]\nport={mysqlPort}\n");
        File.WriteAllText(Path.Combine(root.RootPath, "redis", "db.conf"),
            $"port {redisPort}\nlogfile \"{slash}/logs/redis.log\"\ndir \"{slash}/data/redis\"\nmaxmemory 128mb\nmaxmemory-policy allkeys-lru\n");
        File.WriteAllText(Path.Combine(root.RootPath, "rabbitmq", "rabbitmq.conf"),
            $"listeners.tcp.default = 127.0.0.1:{rabbitPort}\nmanagement.tcp.port = {rabbitMgmtPort}\nvm_memory_high_watermark.absolute = 256MiB\n");
        File.WriteAllText(Path.Combine(root.RootPath, "elasticsearch", "config", "elasticsearch.yml"),
            $"http.port: {esPort}\npath.data: {slash}/data/elasticsearch\npath.logs: {slash}/logs/elasticsearch\n");
        File.WriteAllText(Path.Combine(root.RootPath, "elasticsearch", "config", "jvm.options.d", "heap.options"),
            "-Xms512m\n-Xmx512m\n");
    }

    private void WriteFakeConfigs(RootContext root)
    {
        var ports = UniqueFreePorts(5);
        WriteFakeConfigs(root, ports[0], ports[1], ports[2], ports[3], ports[4]);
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

    private static Catalog RedisCatalog(string sha, params string[] actions)
    {
        var catalog = new Catalog();
        catalog.Components =
        [
            new CatalogEntry
            {
                Id = "redis", Version = "0-test",
                Urls = ["https://example.invalid/redis.zip"],
                Sha256 = sha, SizeBytes = 1000, UnpackedBytes = 0,
                StripTopFolder = "top", ExpectedExeRel = "redis/redis-server.exe",
                PostInstallActions = actions.Length == 0 ? ["writeConfig"] : actions,
            },
        ];
        return catalog;
    }

    // ------------------------------------------------------------ 配置解析 / 搬家修复

    [Fact]
    public void ConfigText_SpacesAndUnicodePaths_IniAndRedis_NotTruncated()
    {
        var ini = ConfigDocument.FromText(
            "[mysqld]\nbasedir=C:/My Projects/中间件/mysql  # keep\r\ndatadir=C:/My Projects/data/mysql\r\n[client]\nport=3306\r\n",
            ConfigFormat.Ini, hasBom: false, newline: "\r\n");
        Assert.True(ini.TryGetValue("basedir", out var bd, "mysqld"));
        Assert.Equal("C:/My Projects/中间件/mysql", bd);
        ini.SetValue("basedir", "C:/New Place/中间件/mysql", section: "mysqld");
        Assert.Contains("basedir=C:/New Place/中间件/mysql  # keep", ini.ToText());

        var redis = ConfigDocument.FromText(
            "port 6379\nlogfile \"C:/My Projects/日志/redis.log\"  # log path\ndir \"C:/My Projects/data/redis\"\n",
            ConfigFormat.Redis);
        Assert.True(redis.TryGetValue("logfile", out var lf));
        Assert.Equal("\"C:/My Projects/日志/redis.log\"", lf);
        redis.SetValue("logfile", "\"C:/New Place/日志/redis.log\"");
        Assert.Contains("logfile \"C:/New Place/日志/redis.log\"  # log path", redis.ToText());
    }

    [Fact]
    public void ConfigText_MissingIniKey_AppendsIntoRequestedSection()
    {
        var doc = ConfigDocument.FromText("[mysqld]\nport=3306\n\n[client]\nport=3306\n", ConfigFormat.Ini);
        doc.SetValue("innodb_buffer_pool_size", "256M", section: "mysqld");
        var text = doc.ToText();
        var mysqld = text.IndexOf("[mysqld]", StringComparison.Ordinal);
        var client = text.IndexOf("[client]", StringComparison.Ordinal);
        var key = text.IndexOf("innodb_buffer_pool_size=256M", StringComparison.Ordinal);
        Assert.True(mysqld >= 0 && client > mysqld && key > mysqld && key < client, text);
        Assert.True(doc.TryGetValue("innodb_buffer_pool_size", out var v, "mysqld"));
        Assert.Equal("256M", v);
    }

    [Fact]
    public void RootManager_RepairWithSpacesAndUnicodeRoot_PreservesConfig()
    {
        var root = new RootContext(Path.Combine(_dir, "空间 Unicode 目录"));
        root.EnsureLayout();
        WriteFakeConfigs(root);
        var slash = root.ToSlash(root.RootPath);
        var iniPath = Path.Combine(root.RootPath, "mysql", "my.ini");
        var ini = File.ReadAllText(iniPath)
            .Replace($"basedir={slash}/mysql", "basedir=C:/Old Place/中间件/mysql # keep-basedir")
            .Replace($"datadir={slash}/data/mysql", "datadir=C:/Old Place/数据/mysql");
        File.WriteAllText(iniPath, ini);
        var redisPath = Path.Combine(root.RootPath, "redis", "db.conf");
        var redis = File.ReadAllText(redisPath)
            .Replace($"logfile \"{slash}/logs/redis.log\"", "logfile \"C:/Old Place/日志/redis.log\" # keep-log")
            .Replace($"dir \"{slash}/data/redis\"", "dir \"C:/Old Place/数据/redis\"");
        File.WriteAllText(redisPath, redis);

        var store = new ConfigStore(root);
        store.Reload();
        Assert.False(store.HasErrors, string.Join("; ", store.Errors));
        var manager = new RootManager(root, store, new DevLog(root));
        var plan = manager.BuildRepairPlan();
        Assert.Contains(plan, p => p.FileRel == "mysql/my.ini" && p.ConfigKey == "basedir");
        Assert.Contains(plan, p => p.FileRel == "redis/db.conf" && p.ConfigKey == "logfile");
        manager.ApplyRepairPlan(plan, () => false);

        var iniAfter = File.ReadAllText(iniPath);
        Assert.Contains($"basedir={slash}/mysql # keep-basedir", iniAfter);
        Assert.Contains($"datadir={slash}/data/mysql", iniAfter);
        Assert.Contains("innodb_buffer_pool_size=64M", iniAfter);
        Assert.DoesNotContain("Old Place", iniAfter);
        var redisAfter = File.ReadAllText(redisPath);
        Assert.Contains($"logfile \"{slash}/logs/redis.log\" # keep-log", redisAfter);
        Assert.Contains($"dir \"{slash}/data/redis\"", redisAfter);
        Assert.Contains("maxmemory 128mb", redisAfter);
        Assert.DoesNotContain("Old Place", redisAfter);
    }

    [Fact]
    public void ConfigStore_Reload_ExposesInvalidValues_AndDoesNotDefaultPort()
    {
        var root = new RootContext(Path.Combine(_dir, "invalid-config"));
        root.EnsureLayout();
        WriteFakeConfigs(root);
        var iniPath = Path.Combine(root.RootPath, "mysql", "my.ini");
        File.WriteAllText(iniPath, File.ReadAllText(iniPath).Replace("port=", "port=99999#"));
        var redisPath = Path.Combine(root.RootPath, "redis", "db.conf");
        File.WriteAllText(redisPath, File.ReadAllText(redisPath).Replace("allkeys-lru", "bad-policy"));

        var store = new ConfigStore(root);
        var errorCount = store.Reload();
        Assert.True(errorCount > 0);
        Assert.Contains("mysql.port", store.Errors.Keys);
        Assert.Null(store.GetPort("mysql"));
        Assert.Contains("redis.policy", store.Errors.Keys);
        Assert.Null(store.GetOption("redis.policy"));
        Assert.NotNull(store.GetPort("redis"));
    }

    [Fact]
    public async Task Start_WithInvalidConfig_RejectsBeforeLaunch()
    {
        var root = new RootContext(Path.Combine(_dir, "start-invalid-config"));
        root.EnsureLayout();
        WriteFakeConfigs(root);
        var iniPath = Path.Combine(root.RootPath, "mysql", "my.ini");
        File.WriteAllText(iniPath, File.ReadAllText(iniPath).Replace("port=", "port=70000#"));
        CopyPingAs(Path.Combine(root.RootPath, "mysql", "bin", "mysqld.exe"));
        var config = new ConfigStore(root);
        var sup = new Supervisor(root, config, new DevLog(root), () => false,
            _ => (InstallState.Installed, "test"));
        try
        {
            var ex = await Assert.ThrowsAsync<SupervisorException>(() =>
                sup.StartAsync("mysql", null, CancellationToken.None));
            Assert.Contains("配置", ex.Message);
            Assert.False(File.Exists(Path.Combine(root.RunDir, "mysql-launch.cmd")));
        }
        finally
        {
            KillUnderRoot(root);
        }
    }

    // ------------------------------------------------------------ 启动脚本非 ASCII 路径

    [Fact]
    public void LaunchScripts_UnicodeSpaceRoot_ArePureAsciiAndRelative()
    {
        var root = new RootContext(Path.Combine(_dir, "运行 目录"));
        root.EnsureLayout();
        foreach (var d in Descriptors.Services)
        {
            var script = LaunchScripts.Build(d, root, "DBDEV-TESTCOOKIE");
            Assert.All(script, ch => Assert.True(ch < 0x80, $"{d.Id} 启动脚本必须是纯 ASCII"));
            Assert.Contains("%~dp0", script);
            Assert.DoesNotContain("运行", script);
            Assert.DoesNotContain(root.RootPath, script);
            if (d.Id == "rabbitmq") Assert.DoesNotContain("cd /d", script);
            else Assert.Contains("cd /d", script);
        }
    }

    [Fact]
    public void LaunchScript_UnicodeSpaceRoot_ExecutesRelativeBatch()
    {
        var root = new RootContext(Path.Combine(_dir, "运行 目录"));
        root.EnsureLayout();
        var binDir = Path.Combine(root.RootPath, "elasticsearch", "bin");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(Path.Combine(root.LogsDir, "elasticsearch"));
        var launcher = Path.Combine(root.RunDir, "es-test-launch.cmd");
        File.WriteAllText(launcher, LaunchScripts.Build(Descriptors.ById("es")!, root), Encoding.ASCII);
        File.WriteAllText(Path.Combine(binDir, "elasticsearch.bat"),
            "@echo off\r\necho launched> marker.txt\r\n", Encoding.ASCII);

        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add(launcher);
        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(10000));
        var marker = Path.Combine(root.RootPath, "elasticsearch", "marker.txt");
        Assert.True(File.Exists(marker), "启动脚本应能在含空格/中文的根目录下执行相对路径批处理");
        Assert.Contains("launched", File.ReadAllText(marker));
    }

    // ------------------------------------------------------------ 修复回滚 / MySQL 初始化

    [Fact]
    public async Task MysqlInit_WhenConfiguredPortOccupied_AbortsBeforeInitializeAndRollsBackRepair()
    {
        var root = new RootContext(Path.Combine(_dir, "mysql-init-port-root"));
        root.EnsureLayout();
        var ports = UniqueFreePorts(5);
        var mysqlDir = Path.Combine(root.RootPath, "mysql");
        Directory.CreateDirectory(mysqlDir);
        File.WriteAllText(Path.Combine(mysqlDir, "old-marker.txt"), "old");
        WriteFakeConfigs(root, ports[0], ports[1], ports[2], ports[3], ports[4]);
        var zip = MakeZip("mysql-repair.zip", [("top/bin/mysqld.exe", "fake")]);
        var catalog = new Catalog();
        catalog.Components =
        [
            new CatalogEntry
            {
                Id = "mysql", Version = "0-test",
                Urls = ["https://example.invalid/mysql.zip"],
                Sha256 = HashUtil.Sha256File(zip), SizeBytes = 1000,
                StripTopFolder = "top", ExpectedExeRel = "mysql/bin/mysqld.exe",
                PostInstallActions = ["writeConfig", "initMysql"],
            },
        ];
        using var occupied = new TcpListener(IPAddress.Loopback, ports[0]);
        occupied.Start();
        var provisioner = MakeProvisioner(root, catalog);
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("mysql", new InstallOptions(zip, Repair: true), null, CancellationToken.None));
        Assert.Contains("占用", ex.Message);
        Assert.Contains("已恢复原安装", ex.Message);
        Assert.Equal("old", File.ReadAllText(Path.Combine(mysqlDir, "old-marker.txt")));
        Assert.True(File.Exists(Path.Combine(mysqlDir, "my.ini")));
    }


    [Fact]
    public async Task Repair_SmokeFailure_RestoresBackupAndDoesNotRegisterNeedsRepair()
    {
        var root = new RootContext(Path.Combine(_dir, "repair-root"));
        root.EnsureLayout();
        var redisDir = Path.Combine(root.RootPath, "redis");
        Directory.CreateDirectory(redisDir);
        File.WriteAllText(Path.Combine(redisDir, "old-marker.txt"), "old");
        var oldConf = Path.Combine(redisDir, "db.conf");
        File.WriteAllText(oldConf, "port not-a-port\n");
        var zip = MakeZip("repair.zip", [("top/redis-server.exe", "fake"), ("top/new-file.txt", "new")]);
        var provisioner = MakeProvisioner(root, RedisCatalog(HashUtil.Sha256File(zip), "writeConfig", "smokeTest"));

        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(zip, Repair: true), null, CancellationToken.None));
        Assert.Null(ex.Partial);
        Assert.Contains("已恢复原安装", ex.Message);
        Assert.Equal("old", File.ReadAllText(Path.Combine(redisDir, "old-marker.txt")));
        Assert.Equal("port not-a-port\n", File.ReadAllText(oldConf));
        Assert.False(File.Exists(Path.Combine(redisDir, "new-file.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.StagingDir));
    }

    // ------------------------------------------------------------ 缓存预检 / 哈希校验

    [Fact]
    public async Task Preflight_ValidDownloadsCache_SkipsNetworkAndAllowsOfflineRepair()
    {
        var root = new RootContext(Path.Combine(_dir, "cache-root"));
        root.EnsureLayout();
        var zip = MakeZip("cached.zip", [("top/redis-server.exe", "fake")]);
        var hash = HashUtil.Sha256File(zip);
        Directory.CreateDirectory(root.DownloadsDir);
        File.Copy(zip, Path.Combine(root.DownloadsDir, "redis.zip"), overwrite: true);
        var redisDir = Path.Combine(root.RootPath, "redis");
        Directory.CreateDirectory(redisDir);
        File.WriteAllText(Path.Combine(redisDir, "old.txt"), "old");

        var provisioner = MakeProvisioner(root, RedisCatalog(hash));
        var result = await provisioner.InstallAsync("redis", new InstallOptions(Repair: true), null, CancellationToken.None);
        Assert.True(result.Verified);
        Assert.True(File.Exists(Path.Combine(redisDir, "redis-server.exe")));
        Assert.False(File.Exists(Path.Combine(redisDir, "old.txt")));
    }

    [Fact]
    public async Task Provisioner_LocalZipActualHashMismatch_RejectedBeforeInstall()
    {
        var root = new RootContext(Path.Combine(_dir, "hash-root"));
        root.EnsureLayout();
        var zip = MakeZip("badhash.zip", [("top/redis-server.exe", "fake")]);
        var provisioner = MakeProvisioner(root, RedisCatalog(new string('0', 64)));
        var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
            provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None));
        Assert.Contains("SHA256", ex.Message);
        Assert.False(Directory.Exists(Path.Combine(root.RootPath, "redis")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root.StagingDir));
    }

    // ------------------------------------------------------------ 端口冲突 / 端口变化

    [Fact]
    public void CheckPortConflicts_DetectsBatchDuplicates_AndOtherStoppedComponentPorts()
    {
        var root = new RootContext(Path.Combine(_dir, "conflict-root"));
        root.EnsureLayout();
        var ports = UniqueFreePorts(5);
        WriteFakeConfigs(root, ports[0], ports[1], ports[2], ports[3], ports[4]);
        var engine = new AppEngine(root);
        engine.Config.Reload();
        Assert.False(engine.Config.HasErrors, string.Join("; ", engine.Config.Errors));

        var dupPort = UniqueFreePorts(1)[0];
        var dup = engine.CheckPortConflicts([("mysql.port", dupPort, null), ("redis.port", dupPort, null)]);
        Assert.NotNull(dup);
        Assert.Contains(dupPort.ToString(), dup);
        Assert.Contains("相同端口", dup);

        var stopped = engine.CheckPortConflicts([("mysql.port", ports[1], null)]);
        Assert.NotNull(stopped);
        Assert.Contains(ports[1].ToString(), stopped);
        Assert.Contains("Redis", stopped);

        var rabbit = engine.CheckPortConflicts([("rabbitmq.port", ports[3], null)]);
        Assert.NotNull(rabbit);
        Assert.Contains("RabbitMQ", rabbit);

        var okPort = UniqueFreePorts(1)[0];
        Assert.Null(engine.CheckPortConflicts([("mysql.port", okPort, null)]));
    }

    [Fact]
    public async Task PortChangeWhileRunning_StillDetected_StopKillsProcess_SavePortRejectsWithoutRestart()
    {
        var root = new RootContext(Path.Combine(_dir, "port-change-root"));
        root.EnsureLayout();
        var redis = Descriptors.ById("redis")!;
        Templates.WriteAll(redis, root, overwrite: true);
        var ports = UniqueFreePorts(3);
        var oldPort = ports[0];
        var newPort = ports[1];
        var savePort = ports[2];
        var confPath = Path.Combine(root.RootPath, "redis", "db.conf");
        var doc = ConfigDocument.Load(confPath, ConfigFormat.Redis);
        doc.SetValue("port", oldPort.ToString());
        doc.Save(confPath);

        var exePath = Path.Combine(root.RootPath, "redis", "redis-server.exe");
        CopyPingAs(exePath);
        var fake = StartLongRunningPingCopy(exePath);
        try
        {
            Directory.CreateDirectory(root.RunDir);
            var pidFile = Path.Combine(root.RunDir, "redis.pid");
            File.WriteAllText(pidFile, $"{fake.Id}\n{oldPort}\n", Encoding.ASCII);
            var config = new ConfigStore(root);
            config.Reload();
            var log = new DevLog(root);
            var sup = new Supervisor(root, config, log, () => false, _ => (InstallState.Installed, "test"));
            var snap = sup.SnapshotOf("redis");
            Assert.Equal(RuntimeState.Running, snap.Runtime);
            Assert.Equal(oldPort, snap.Port);

            // 运行中把配置端口改成新端口：快照仍应识别旧进程为 Running，而不是丢失组件。
            doc = ConfigDocument.Load(confPath, ConfigFormat.Redis);
            doc.SetValue("port", newPort.ToString());
            doc.Save(confPath);
            config.Reload();
            snap = sup.SnapshotOf("redis");
            Assert.Equal(RuntimeState.Running, snap.Runtime);

            // 运行中不允许“只保存不重启”修改端口。
            var engine = new AppEngine(root);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.SaveConfigAsync([("redis.port", savePort, null)], restartAffected: false));
            Assert.Contains("重启", ex.Message);
            Assert.Equal(newPort, engine.Config.GetPort("redis"));

            // 停止必须定位并杀掉旧监听进程，不能按新端口找不到就误报成功。
            await sup.StopAsync("redis");
            Assert.True(WaitUntil(() => !IsProcessAlive(fake.Id)));
            Assert.Equal(RuntimeState.Stopped, sup.SnapshotOf("redis").Runtime);
            Assert.False(File.Exists(pidFile));
        }
        finally
        {
            try { if (!fake.HasExited) fake.Kill(entireProcessTree: true); } catch { }
            fake.Dispose();
        }
    }

    // ------------------------------------------------------------ 启动取消 / 全部启停取消

    [Fact]
    public async Task Start_Cancellation_KillsLaunchedProcessTree()
    {
        var root = new RootContext(Path.Combine(_dir, "cancel-root"));
        root.EnsureLayout();
        var es = Descriptors.ById("es")!;
        Templates.WriteAll(es, root, overwrite: true);
        var port = FreePort();
        var ymlPath = Path.Combine(root.RootPath, "elasticsearch", "config", "elasticsearch.yml");
        var yml = File.ReadAllText(ymlPath);
        File.WriteAllText(ymlPath, System.Text.RegularExpressions.Regex.Replace(yml, @"http\.port:\s*\d+", $"http.port: {port}"));
        var binDir = Path.Combine(root.RootPath, "elasticsearch", "bin");
        Directory.CreateDirectory(binDir);
        CopyPingAs(Path.Combine(binDir, "fakechild.exe"));
        File.WriteAllText(Path.Combine(binDir, "elasticsearch.bat"),
            "@echo off\r\n\"%~dp0fakechild.exe\" -n 120 127.0.0.1 >nul\r\n", Encoding.ASCII);

        var config = new ConfigStore(root);
        config.Reload();
        Assert.False(config.HasErrors, string.Join("; ", config.Errors));
        var log = new DevLog(root);
        var sup = new Supervisor(root, config, log, () => false, _ => (InstallState.Installed, "test"));
        using var cts = new CancellationTokenSource();
        try
        {
            var startTask = sup.StartAsync("es", null, cts.Token);
            var found = WaitUntil(() =>
            {
                foreach (var p in Process.GetProcessesByName("fakechild"))
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (path is not null && RootContext.Normalize(path)
                                .StartsWith(RootContext.Normalize(root.RootPath) + "\\", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                return false;
            });
            Assert.True(found, "应已启动假组件进程");
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask);
            Assert.True(WaitUntil(() =>
            {
                foreach (var p in Process.GetProcessesByName("fakechild"))
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (path is not null && RootContext.Normalize(path)
                                .StartsWith(RootContext.Normalize(root.RootPath) + "\\", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                return true;
            }, 5000), "取消后启动的进程树应被清理");
            Assert.Equal(RuntimeState.Stopped, sup.SnapshotOf("es").Runtime);
        }
        finally
        {
            KillUnderRoot(root);
        }
    }

    [Fact]
    public async Task StartAllAndStopAll_PropagateCancellation()
    {
        var root = new RootContext(Path.Combine(_dir, "all-cancel-root"));
        root.EnsureLayout();
        var config = new ConfigStore(root);
        var sup = new Supervisor(root, config, new DevLog(root), () => false,
            _ => (InstallState.NotInstalled, null));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sup.StartAllAsync(null, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sup.StopAllAsync(null, cts.Token));
    }

    // ------------------------------------------------------------ 跨进程门 / CLI restart all

    [Fact]
    public async Task Provisioner_WhenGlobalProvisionGateHeld_RejectsConcurrentInstall()
    {
        var root = new RootContext(Path.Combine(_dir, "gate-root"));
        root.EnsureLayout();
        var zip = MakeZip("gate.zip", [("top/redis-server.exe", "fake")]);
        var provisioner = MakeProvisioner(root, RedisCatalog(HashUtil.Sha256File(zip)));
        Assert.True(CrossProcessGate.TryEnterProvision(root.RootPath));
        try
        {
            var ex = await Assert.ThrowsAsync<ProvisionException>(() =>
                provisioner.InstallAsync("redis", new InstallOptions(zip), null, CancellationToken.None));
            Assert.Contains("另一个安装", ex.Message);
        }
        finally
        {
            CrossProcessGate.ExitProvision(root.RootPath);
        }
    }

    [Fact]
    public async Task CliRestartAll_PreservesStopFailureInResults()
    {
        var root = new RootContext(Path.Combine(_dir, "cli-restart-root"));
        root.EnsureLayout();
        var ports = UniqueFreePorts(5);
        WriteFakeConfigs(root, ports[0], ports[1], ports[2], ports[3], ports[4]);
        using var listener = new TcpListener(IPAddress.Loopback, ports[1]);
        listener.Start();
        var engine = new AppEngine(root);
        var oldOut = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            var code = await CliRunner.RunAsync(engine, ["restart", "all"], CancellationToken.None);
            Assert.Equal(1, code);
            var text = writer.ToString();
            Assert.Contains("停止失败，未重启", text);
            Assert.Contains("redis", text);
        }
        finally
        {
            Console.SetOut(oldOut);
        }
    }

    // ------------------------------------------------------------ 移除不吞停止失败

    [Fact]
    public async Task Remove_WhenStopFails_DoesNotDeleteProgramFiles()
    {
        var root = new RootContext(Path.Combine(_dir, "remove-fail-root"));
        root.EnsureLayout();
        var ports = UniqueFreePorts(5);
        WriteFakeConfigs(root, ports[0], ports[1], ports[2], ports[3], ports[4]);
        var redisDir = Path.Combine(root.RootPath, "redis");
        Directory.CreateDirectory(redisDir);
        var marker = Path.Combine(redisDir, "keep.txt");
        File.WriteAllText(marker, "keep");

        // 占用 Redis 配置端口的外部进程（测试进程自身监听），Stop 会判定为外部占用而失败。
        using var listener = new TcpListener(IPAddress.Loopback, ports[1]);
        listener.Start();
        var provisioner = MakeProvisioner(root, new Catalog());
        await Assert.ThrowsAsync<SupervisorException>(() =>
            provisioner.RemoveAsync("redis", deleteData: true, deleteLogs: true, CancellationToken.None));
        Assert.True(File.Exists(marker));
        Assert.True(Directory.Exists(redisDir));
    }

    [Fact]
    public async Task Remove_WhenCanceled_DoesNotDeleteProgramFiles()
    {
        var root = new RootContext(Path.Combine(_dir, "remove-cancel-root"));
        root.EnsureLayout();
        var redisDir = Path.Combine(root.RootPath, "redis");
        Directory.CreateDirectory(redisDir);
        var marker = Path.Combine(redisDir, "keep.txt");
        File.WriteAllText(marker, "keep");
        var provisioner = MakeProvisioner(root, new Catalog());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provisioner.RemoveAsync("redis", deleteData: false, deleteLogs: false, cts.Token));
        Assert.True(File.Exists(marker));
    }

    // ------------------------------------------------------------ state.json schema 过高

    [Fact]
    public void AppState_SchemaTooNew_IsReadOnlyProtectedAndNeverOverwritten()
    {
        var root = new RootContext(Path.Combine(_dir, "schema-root"));
        root.EnsureLayout();
        var redisDir = Path.Combine(root.RootPath, "redis");
        Directory.CreateDirectory(redisDir);
        File.WriteAllText(Path.Combine(redisDir, "redis-server.exe"), "fake");
        var original = "{\"schema\":99,\"rootPath\":\"C:\\\\Future\\\\Root\",\"components\":{},\"futureField\":\"keep-me\"}";
        var statePath = AppState.StateFile(root);
        File.WriteAllText(statePath, original, new UTF8Encoding(false));

        var engine = new AppEngine(root);
        Assert.True(engine.State.SchemaTooNew);
        Assert.True(engine.ReadOnly);
        Assert.Equal(99, engine.State.Schema);
        Assert.Throws<InvalidOperationException>(() => engine.ApplyPathRepair());

        engine.ScanAdoption();
        engine.PersistState();
        engine.RegisterResult("redis", new ProvisionResult("9.9.9", "local", true, false, null));
        Assert.Throws<InvalidOperationException>(() => engine.State.Save(root));
        Assert.Equal(original, File.ReadAllText(statePath, Encoding.UTF8));
    }

    // ------------------------------------------------------------ GUI 外部变化刷新

    [Fact]
    public void AppEngine_RefreshInstallStateIfChanged_PicksUpExternalExeAndStateChanges()
    {
        var root = new RootContext(Path.Combine(_dir, "refresh-state-root"));
        root.EnsureLayout();
        var engine = new AppEngine(root);
        Assert.Equal(InstallState.NotInstalled, engine.Supervisor.SnapshotOf("redis").Install);

        var exe = Path.Combine(root.RootPath, "redis", "redis-server.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "fake");
        var state = new AppState { RootPath = root.RootPath, Schema = AppState.CurrentSchema };
        state.Components["redis"] = new ComponentRegistration
        {
            Version = "9.9.9", Source = "download", Verified = true, NeedsRepair = false,
        };
        state.Save(root);

        var snap = engine.Supervisor.SnapshotOf("redis");
        Assert.Equal(InstallState.Installed, snap.Install);
        Assert.Equal("9.9.9", snap.Version);

        File.Delete(exe);
        snap = engine.Supervisor.SnapshotOf("redis");
        Assert.Equal(InstallState.Missing, snap.Install);

        new AppState { RootPath = root.RootPath, Schema = AppState.CurrentSchema }.Save(root);
        snap = engine.Supervisor.SnapshotOf("redis");
        Assert.Equal(InstallState.NotInstalled, snap.Install);
    }
}
