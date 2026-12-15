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
