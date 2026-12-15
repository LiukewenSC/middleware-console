using System.Security.Cryptography;
using System.Text;

namespace MiddlewareConsole.Core;

/// <summary>全新安装时生成的初始配置（低内存本地开发基线，路径指向当前根）。</summary>
public static class Templates
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    private static void Write(string path, string content, bool overwrite)
    {
        if (!overwrite && File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteText(path, content.Replace("\r\n", "\n").Replace("\n", "\r\n"), Utf8NoBom);
    }

    /// <summary>
    /// 写初始配置。overwrite=true 用于全新安装（覆盖压缩包自带的 stock 配置）；
    /// overwrite=false 用于修复（只补缺失文件，保留用户已有配置）。
    /// </summary>
    public static void WriteAll(ComponentDescriptor d, RootContext root, bool overwrite)
    {
        switch (d.Id)
        {
            case "mysql": WriteMysql(root, overwrite); break;
            case "redis": WriteRedis(root, overwrite); break;
            case "rabbitmq": WriteRabbit(root, overwrite); break;
            case "es": WriteElastic(root, overwrite); break;
            case "nacos": WriteNacos(root, overwrite); break;
            default: throw new InvalidOperationException($"未知组件配置模板：{d.Id}");
        }
    }

    private static void WriteMysql(RootContext root, bool overwrite)
    {
        Directory.CreateDirectory(Path.Combine(root.DataDir, "mysql"));
        // log_error 指向 logs\，模板写入时顺带保证目录在（中途被删过时全新安装不因日志目录缺失冒烟失败）。
        Directory.CreateDirectory(root.LogsDir);
        var slash = root.ToSlash(root.Combine("mysql"));
        var data = root.ToSlash(Path.Combine(root.DataDir, "mysql"));
        var log = root.ToSlash(Path.Combine(root.LogsDir, "mysql-error.log"));
        Write(root.Combine("mysql", "my.ini"), $$"""
            [mysqld]
            basedir="{{slash}}"
            datadir="{{data}}"
            port=3306
            bind-address=127.0.0.1
            mysqlx=0
            character-set-server=utf8mb4
            collation-server=utf8mb4_0900_ai_ci

            # ---- low memory / local dev ----
            innodb_buffer_pool_size=64M
            innodb_buffer_pool_instances=1
            innodb_log_buffer_size=8M
            key_buffer_size=16M
            max_connections=50
            table_open_cache=200
            tmp_table_size=16M
            max_heap_table_size=16M
            performance_schema=OFF
            skip-log-bin
            innodb_flush_log_at_trx_commit=2
            max_allowed_packet=64M
            log_error="{{log}}"
            log_error_verbosity=2

            [client]
            port=3306
            host=127.0.0.1
            """, overwrite);
    }

    private static void WriteRedis(RootContext root, bool overwrite)
    {
        Directory.CreateDirectory(Path.Combine(root.DataDir, "redis"));
        var log = root.ToSlash(Path.Combine(root.LogsDir, "redis.log"));
        var data = root.ToSlash(Path.Combine(root.DataDir, "redis"));
        Write(root.Combine("redis", "db.conf"), $$"""
            # Redis local dev/test config (started via MiddlewareConsole; keep db.conf in the server working directory)

            bind 127.0.0.1
            protected-mode yes
            port 6379
            tcp-backlog 511
            timeout 0
            tcp-keepalive 300

            daemonize no
            supervised no
            loglevel notice
            logfile "{{log}}"
            databases 16
            always-show-logo no

            appendonly yes
            appenddirname "appendonlydir"
            appendfilename "appendonly.aof"
            appendfsync everysec
            no-appendfsync-on-rewrite no
            auto-aof-rewrite-percentage 100
            auto-aof-rewrite-min-size 64mb

            dir "{{data}}"
            maxmemory 128mb
            maxmemory-policy allkeys-lru
            """, overwrite);
    }

    private static void WriteElastic(RootContext root, bool overwrite)
    {
        Directory.CreateDirectory(Path.Combine(root.DataDir, "elasticsearch"));
        Directory.CreateDirectory(Path.Combine(root.LogsDir, "elasticsearch"));
        // ES 的 JVM GC 日志固定写相对路径 logs/gc.log（相对 ES_HOME），必须存在该目录。
        Directory.CreateDirectory(Path.Combine(root.RootPath, "elasticsearch", "logs"));
        var data = root.ToSlash(Path.Combine(root.DataDir, "elasticsearch"));
        var logs = root.ToSlash(Path.Combine(root.LogsDir, "elasticsearch"));
        Write(root.Combine("elasticsearch", "config", "elasticsearch.yml"), $$"""
            cluster.name: local-dev
            node.name: local-node
            discovery.type: single-node

            network.host: 127.0.0.1
            http.port: 9200
            transport.port: 9300

            path.data: "{{data}}"
            path.logs: "{{logs}}"

            # Local test: disable security authentication
            xpack.security.enabled: false
            xpack.security.enrollment.enabled: false
            xpack.security.transport.ssl.enabled: false
            xpack.security.http.ssl.enabled: false

            # Reduce memory and background overhead
            xpack.ml.enabled: false
            ingest.geoip.downloader.enabled: false
            cluster.routing.allocation.disk.threshold_enabled: false

            action.destructive_requires_name: true
            """, overwrite);
        Write(root.Combine("elasticsearch", "config", "jvm.options.d", "heap.options"), """
            # Elasticsearch local dev heap size (managed by MiddlewareConsole)
            -Xms512m
            -Xmx512m
            """, overwrite);
    }

    /// <summary>Nacos JDBC URL（主机/端口/库名由页面托管键拼装，参数部分沿用现 URL 或官方默认）。</summary>
    internal static string ComposeNacosJdbcUrl(string host, int port, string dbName, string? existingUrl = null)
    {
        var query = "";
        if (existingUrl is not null)
        {
            var q = existingUrl.IndexOf('?');
            if (q >= 0) query = existingUrl[q..];
        }
        if (query.Length == 0)
            query = "?characterEncoding=utf8&connectTimeout=1000&socketTimeout=3000&autoReconnect=true&useUnicode=true&useSSL=false&serverTimezone=UTC";
        return $"jdbc:mysql://{host}:{port}/{dbName}{query}";
    }

    internal static string ComposeNacosJdbcUrl(string dbName, int mysqlPort) =>
        ComposeNacosJdbcUrl("127.0.0.1", mysqlPort, dbName);

    /// <summary>把 JDBC URL 的库名段替换为新名（保留主机/端口/参数），无法识别返回 null。</summary>
    internal static string? ReplaceDatabaseInJdbcUrl(string url, string dbName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(url, @"^(jdbc:mysql://[^/]+/)[^?#]*");
        return m.Success ? m.Groups[1].Value + dbName + url[m.Length..] : null;
    }

    /// <summary>读本工程 MySQL 的 [mysqld] port 作为 Nacos 回填默认端口；读不到回退 3306。</summary>
    internal static int ReadProjectMysqlPort(RootContext root)
    {
        try
        {
            var ini = root.Combine("mysql", "my.ini");
            if (!File.Exists(ini)) return 3306;
            var inMysqld = false;
            foreach (var raw in File.ReadAllLines(ini))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) { inMysqld = line.Equals("[mysqld]", StringComparison.OrdinalIgnoreCase); continue; }
                if (inMysqld && line.StartsWith("port", StringComparison.OrdinalIgnoreCase))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 0 && int.TryParse(line[(eq + 1)..].Trim(), out var p) && p is > 0 and <= 65535) return p;
                }
            }
        }
        catch { }
        return 3306;
    }

    /// <summary>
    /// Derby 数据默认落到根 data\nacos：官方按 nacos.home 推导数据路径无法直接配置，
    /// 故在程序内 nacos\data 建目录联接指向根 data\nacos（升级程序时只拷 data\ 即可）。既有真实目录先把内容搬过去再联接（旧装迁移）。
    /// </summary>
    private static void EnsureNacosDataJunction(RootContext root, string progDir)
    {
        var progData = Path.Combine(progDir, "data");
        var realData = root.Combine("data", "nacos");
        Directory.CreateDirectory(realData);
        if (Directory.Exists(progData))
        {
            var info = new DirectoryInfo(progData);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return; // 已有联接（含自定义指向）保留
            Provisioner.CopyDirectory(progData, realData);
            Directory.Delete(progData, recursive: true);
        }
        var psi = Proc.Hidden(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            ["/c", "mklink", "/J", progData, realData]);
        var (code, output) = Proc.RunAsync(psi, 30000).GetAwaiter().GetResult();
        if (code != 0 || !Directory.Exists(progData))
            throw new InvalidOperationException($"创建 Nacos 数据目录联接失败（{progData} -> {realData}）：{output.Trim()}");
    }

    private static void WriteNacos(RootContext root, bool overwrite)
    {
        Directory.CreateDirectory(Path.Combine(root.LogsDir, "nacos"));
        var progDir = root.Combine("nacos");
        var propsPath = Path.Combine(progDir, "conf", "application.properties");
        if (!File.Exists(propsPath))
            throw new InvalidOperationException($"Nacos 配置文件不存在：{propsPath}（压缩包布局异常）");

        // 官方 stock 配置只保真改值、不整文件覆盖。
        var doc = ConfigDocument.Load(propsPath, ConfigFormat.Ini);
        string? GetVal(string key) => doc.TryGetValue(key, out var v) ? v : null;

        // 既有 URL（若有）是迁移时的默认来源：旧 sidecar 没有主机/端口键时从 URL 反推，避免覆盖用户已手改的远程连接。
        string defaultHost = "127.0.0.1";
        var defaultPort = ReadProjectMysqlPort(root);
        var defaultDb = "nacos";
        var existingUrl = GetVal("nacos.plugin.datasource.db.url.0");
        if (existingUrl is not null)
        {
            var m = System.Text.RegularExpressions.Regex.Match(existingUrl.Trim().Trim('"'),
                @"^jdbc:mysql://([^/:?]+)(?::([0-9]+))?/([^?]+)");
            if (m.Success)
            {
                defaultHost = m.Groups[1].Value;
                if (int.TryParse(m.Groups[2].Value, out var p) && p is > 0 and <= 65535) defaultPort = p;
                if (System.Text.RegularExpressions.Regex.IsMatch(m.Groups[3].Value, "^[A-Za-z0-9_]+$"))
                    defaultDb = m.Groups[3].Value;
            }
        }

        // sidecar：非官方的页面键（堆/主机/端口/库名/自动建库）。repair 时不覆盖既有值，仅补缺失键。
        var sidecarPath = Path.Combine(progDir, "conf", "middlewareconsole.ini");
        Write(sidecarPath,
            $"heap.mb=512m\ndb.host={defaultHost}\ndb.port={defaultPort}\ndb.name={defaultDb}\ndb.auto-create=true\n", overwrite);
        var sideDoc = ConfigDocument.Load(sidecarPath, ConfigFormat.Ini);
        void EnsureSideKey(string key, string value)
        {
            if (!sideDoc.TryGetValue(key, out var v) || string.IsNullOrWhiteSpace(v))
                sideDoc.SetValue(key, value, allOccurrences: true);
        }
        EnsureSideKey("heap.mb", "512m");
        EnsureSideKey("db.host", defaultHost);
        EnsureSideKey("db.port", defaultPort.ToString());
        EnsureSideKey("db.name", defaultDb);
        EnsureSideKey("db.auto-create", "true");
        sideDoc.Save(sidecarPath);
        string SideVal(string key) => sideDoc.TryGetValue(key, out var v) ? v.Trim() : "";
        var effHost = SideVal("db.host");
        var effPort = int.TryParse(SideVal("db.port"), out var ep) && ep is > 0 and <= 65535 ? ep : defaultPort;
        var effDb = SideVal("db.name");
        if (!System.Text.RegularExpressions.Regex.IsMatch(effDb, "^[A-Za-z0-9_]+$")) effDb = defaultDb;
        if (string.IsNullOrWhiteSpace(effHost)) effHost = defaultHost;

        void Set(string key, string value, bool force)
        {
            if (force || string.IsNullOrWhiteSpace(GetVal(key)))
                doc.SetValue(key, value, allOccurrences: true);
        }

        Set("nacos.server.main.port", "8848", overwrite);
        Set("nacos.console.port", "8080", overwrite);
        Set("nacos.plugin.datasource-dialect.type", "derby", overwrite);
        Set("nacos.plugin.datasource.db.num", "1", overwrite);
        Set("nacos.plugin.datasource.db.url.0", ComposeNacosJdbcUrl(effHost, effPort, effDb, existingUrl), overwrite);
        Set("nacos.plugin.datasource.db.user", "root", overwrite);
        // 密码允许空值（本地空密码）：仅键缺失时补默认，不把用户故意清空的密码改回去。
        if (overwrite || GetVal("nacos.plugin.datasource.db.password") is null)
            doc.SetValue("nacos.plugin.datasource.db.password", "root", allOccurrences: true);

        // auth 密钥仅在缺失/为空时生成（repair 不轮换）；为空会导致 startup.cmd 卡交互输入。
        if (string.IsNullOrWhiteSpace(GetVal("nacos.core.auth.server.identity.key")))
        {
            doc.SetValue("nacos.core.auth.server.identity.key",
                "nacos_identity_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(), allOccurrences: true);
        }
        if (string.IsNullOrWhiteSpace(GetVal("nacos.core.auth.server.identity.value")))
        {
            doc.SetValue("nacos.core.auth.server.identity.value",
                Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(), allOccurrences: true);
        }
        if (string.IsNullOrWhiteSpace(GetVal("nacos.plugin.auth.nacos.token.secret.key")))
        {
            doc.SetValue("nacos.plugin.auth.nacos.token.secret.key",
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), allOccurrences: true);
        }
        doc.Save(propsPath);
        EnsureNacosDataJunction(root, progDir);
    }

    private static void WriteRabbit(RootContext root, bool overwrite)
    {
        Directory.CreateDirectory(Path.Combine(root.DataDir, "rabbitmq"));
        Directory.CreateDirectory(Path.Combine(root.LogsDir, "rabbitmq"));
        // 同一台机器可能有多个绿色环境（例如旧的 C:\Java\DB 和当前目录）。
        // RabbitMQ 默认都用 rabbit@localhost，会因 epmd 节点重名而启动失败；
        // 这里用根路径的稳定哈希生成每个环境独有的节点名。
        var nodeName = $"rabbit_dbdev_{root.StableHash()}@localhost";
        Write(root.Combine("rabbitmq", "rabbitmq.conf"), """
            # RabbitMQ local dev/test (green portable; paths derived, not hardcoded)
            # Loaded via RABBITMQ_CONFIG_FILE in rabbitmq\rabbitmq-env-conf.bat.

            # --- listeners: loopback only ---
            listeners.tcp.default = 127.0.0.1:5672
            num_acceptors.tcp = 2
            management.tcp.ip = 127.0.0.1
            management.tcp.port = 15672
            distribution.listener.interface = 127.0.0.1

            # --- default account (only applied when a fresh database is created) ---
            default_user = guest
            default_pass = guest
            default_vhost = /

            # --- lean memory / flow control ---
            vm_memory_high_watermark.absolute = 256MiB
            disk_free_limit.absolute = 1GB
            max_channels_per_connection = 512
            collect_statistics_interval = 30000

            # --- local-dev compatibility ---
            deprecated_features.permit.transient_nonexcl_queues = true

            # --- logging: file logger with size rotation ---
            log.file = $(RABBITMQ_LOG_BASE)/rabbit@localhost.log
            log.file.level = info
            log.file.rotation.size = 10485760
            log.file.rotation.count = 5
            log.file.rotation.compress = true
            log.console.level = warning
            """, overwrite);
        Write(root.Combine("rabbitmq", "enabled_plugins"), "[rabbitmq_management].\n", overwrite);
        Write(root.Combine("rabbitmq", "rabbitmq-env-conf.bat"), $$"""
            @echo off
            REM RabbitMQ green-portable environment.
            REM All paths are derived from this file's own location (%~dp0 = rabbitmq\),
            REM so the whole runtime folder can be moved without editing anything.
            for %%F in ("%~dp0..\erlang") do set "ERLANG_HOME=%%~fF"
            for %%F in ("%~dp0..\data\rabbitmq") do set "RABBITMQ_BASE=%%~fF"
            for %%F in ("%~dp0..\data\rabbitmq\db") do set "RABBITMQ_MNESIA_BASE=%%~fF"
            for %%F in ("%~dp0..\logs\rabbitmq") do set "RABBITMQ_LOG_BASE=%%~fF"
            for %%F in ("%~dp0rabbitmq") do set "RABBITMQ_CONFIG_FILE=%%~fF"
            for %%F in ("%~dp0enabled_plugins") do set "RABBITMQ_ENABLED_PLUGINS_FILE=%%~fF"
            set RABBITMQ_NODENAME={{nodeName}}
            set ERL_EPMD_ADDRESS=127.0.0.1
            """, overwrite);
    }
}
