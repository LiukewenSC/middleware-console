namespace MiddlewareConsole.Core;

public enum VersionProbeKind { ExeVersion, JarFileName, PluginDirectory, OtpVersionFile, JarManifest }
public enum StartKind { DirectExe, RabbitLaunchCmd, ElasticSearchLaunchCmd, NacosLaunchCmd }
public enum StopKind { MysqlAdmin, RedisCli, RabbitCtl, TaskKillTree }
public enum HealthKind { MysqlPing, RedisPing, RabbitApi, ElasticHealth, NacosHealth, None }

/// <summary>界面托管的一个配置键。</summary>
public sealed class ManagedKeyDef
{
    public required string Id { get; init; }
    public required string ComponentId { get; init; }
    public required string Label { get; init; }
    /// <summary>相对根目录的配置文件路径。</summary>
    public required string FileRel { get; init; }
    public required ConfigFormat Format { get; init; }
    public required string ConfigKey { get; init; }
    public string? Section { get; init; }
    public bool AllOccurrences { get; init; }
    /// <summary>MemoryMB / Port / HostPort / HeapMB / Enum</summary>
    public required string Kind { get; init; }
    /// <summary>MemoryMB 的编码后缀，如 M、mb、MiB、m。</summary>
    public string Suffix { get; init; } = "";
    public double Min { get; init; }
    public double Max { get; init; }
    /// <summary>Enum ick 的可选原始值。</summary>
    public string[]? Options { get; init; }
    /// <summary>HeapMB 同步的另一个键（-Xmx）。</summary>
    public string? SyncConfigKey { get; init; }
    /// <summary>INI 同名键需在多个 section 各写一份（如 MySQL port 在 mysqld/client）；非空时逐 section 校验与保存。</summary>
    public string[]? SyncSections { get; init; }
    public string UnitLabel { get; init; } = "";
    /// <summary>是否为内存类键（参与预设与估算）。</summary>
    public bool IsMemory { get; init; }
    /// <summary>空闲估算系数：额外占用 ≈ 基线 + 值 * Factor（MB）。</summary>
    public double EstimateFactor { get; init; }
    public double EstimateBaseline { get; init; }
    /// <summary>Text 类型的可选正则（全匹配）、是否允许空值、以及页面是否按密码框掩码（仅显示层）。</summary>
    public string? Pattern { get; init; }
    public bool AllowEmpty { get; init; }
    public bool IsPassword { get; init; }

    /// <summary>Enum 规范值：与 Options 大小写不一致时回写规范写法。</summary>
    private string CanonicalOption(string? optionValue)
    {
        if (string.IsNullOrWhiteSpace(optionValue) || Options is null)
            throw new ArgumentException("缺少选项值");
        var hit = Options.FirstOrDefault(o => string.Equals(o, optionValue, StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new ArgumentException($"{Label} 的值不在允许范围内：{string.Join(" / ", Options)}");
    }

    /// <summary>把界面数值/选项编码为配置文件中的原始值。</summary>
    public string Encode(double numericValue, string? optionValue)
    {
        return Kind switch
        {
            "Text" => optionValue ?? "",
            "Enum" => CanonicalOption(optionValue),
            "Port" or "RemotePort" => ((long)Math.Round(numericValue)).ToString(),
            "HostPort" => $"127.0.0.1:{((long)Math.Round(numericValue))}",
            "MemoryMB" => $"{((long)Math.Round(numericValue))}{Suffix}",
            "HeapMB" => $"{((long)Math.Round(numericValue))}m",
            _ => throw new InvalidOperationException($"未知托管键类型 {Kind}"),
        };
    }

    /// <summary>把配置文件原始值解码为界面数值/选项。失败返回 null。</summary>
    public (double? Number, string? Option) Decode(string raw)
    {
        // Text 原样返回（密码等值不做引号剥离）；其余类型沿用原有修剪。
        if (Kind == "Text") return (null, raw);
        var value = raw.Trim().Trim('"');
        switch (Kind)
        {
            case "Enum":
                return Options is not null && Options.Contains(value, StringComparer.OrdinalIgnoreCase)
                    ? (null, Options.First(o => string.Equals(o, value, StringComparison.OrdinalIgnoreCase)))
                    : (null, null);
            case "Port":
            case "RemotePort":
                return int.TryParse(value, out var p) ? (p, null) : (null, null);
            case "HostPort":
            {
                var idx = value.LastIndexOf(':');
                return idx >= 0 && int.TryParse(value[(idx + 1)..], out var hp) ? (hp, null) : (null, null);
            }
            case "MemoryMB":
            case "HeapMB":
                var mb = ParseSizeToMB(value);
                return mb is null ? (null, null) : (mb.Value, null);
            default:
                return (null, null);
        }
    }

    /// <summary>校验界面数值并给出范围说明；非法抛出带说明的异常。</summary>
    public void Validate(double numericValue, string? optionValue)
    {
        if (Kind == "Text")
        {
            var v = optionValue ?? "";
            if (v.Length == 0 && !AllowEmpty)
                throw new ArgumentException($"{Label} 不能为空");
            if (v.Any(char.IsControl))
                throw new ArgumentException($"{Label} 不能包含换行或控制字符");
            if (v != v.Trim())
                throw new ArgumentException($"{Label} 不能以空白开头或结尾");
            if (Pattern is not null && v.Length > 0 &&
                !System.Text.RegularExpressions.Regex.IsMatch(v, Pattern))
                throw new ArgumentException($"{Label} 的格式不合法：{v}");
            return;
        }
        if (Kind == "Enum")
        {
            if (string.IsNullOrWhiteSpace(optionValue) || Options is null ||
                !Options.Contains(optionValue, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"{Label} 的值不在允许范围内：{string.Join(" / ", Options ?? [])}");
            return;
        }
        // 托管数值单位均为整数（MB/MiB/端口/堆），小数在 Encode 时会被静默舍入，必须在校验层拒绝。
        if (double.IsNaN(numericValue) || double.Truncate(numericValue) != numericValue)
            throw new ArgumentException($"{Label} 的值 {numericValue.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} 必须是整数");
        if (numericValue < Min || numericValue > Max)
        {
            var range = Kind is "Port" or "HostPort"
                ? $"允许范围 {Min:0}–{Max:0}"
                : $"允许范围 {Min:0}–{Max:0} {UnitLabel}".Trim();
            throw new ArgumentException($"{Label} 的值 {numericValue:0} 超出范围（{range}）");
        }
    }

    /// <summary>解析常见容量写法为 MB。</summary>
    public static double? ParseSizeToMB(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        var i = 0;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '.')) i++;
        if (i == 0 || !double.TryParse(s[..i], System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var n)) return null;
        var unit = s[i..].Replace(" ", "");
        return unit switch
        {
            "" or "b" => n / (1024d * 1024),
            "k" or "kb" or "kib" => n / 1024d,
            "m" or "mb" or "mib" => n,
            "g" or "gb" or "gib" => n * 1024,
            "t" or "tb" or "tib" => n * 1024 * 1024,
            _ => null,
        };
    }
}

/// <summary>搬家时需要重写的路径型配置字段。</summary>
public sealed class PathKeyDef
{
    public required string FileRel { get; init; }
    public required ConfigFormat Format { get; init; }
    public required string ConfigKey { get; init; }
    public string? Section { get; init; }
    public required Func<RootContext, string> Expected { get; init; }
}

/// <summary>一个可安装/可启停组件的静态描述（版本与下载源在 catalog.json）。</summary>
public sealed class ComponentDescriptor
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    /// <summary>相对根目录的程序目录名，如 mysql。</summary>
    public required string DirName { get; init; }
    /// <summary>相对根目录的主可执行文件路径（用于存在性、版本探测与布局校验）。</summary>
    public required string ExeRel { get; init; }
    public string[] ProcessNames { get; init; } = [];
    /// <summary>归属判定额外允许的程序目录（RabbitMQ 的 erl 位于 erlang\）。</summary>
    public string[] ExtraOwnerDirs { get; init; } = [];
    public VersionProbeKind VersionKind { get; init; }
    public StartKind StartKind { get; init; }
    public StopKind StopKind { get; init; }
    public HealthKind HealthKind { get; init; }
    public int StartupTimeoutSec { get; init; } = 90;
    public required string DataRel { get; init; }
    public required string MainLogRel { get; init; }
    public string? LogDirRel { get; init; }
    public string[] Dependencies { get; init; } = [];
    public string? PrimaryPortKeyId { get; init; }
    public string? SecondaryPortKeyId { get; init; }
    public string AccountUser { get; init; } = "";
    public string AccountPassword { get; init; } = "";
    public List<ManagedKeyDef> ManagedKeys { get; init; } = [];
    public List<PathKeyDef> PathKeys { get; init; } = [];
    /// <summary>该组件全部用户配置文件（相对根目录），修复时原样保留。单一真源，须覆盖 ManagedKeys/PathKeys 的文件与模板-only 文件。</summary>
    public string[] ConfigFiles { get; init; } = [];
    /// <summary>修复时需整树保留的目录（根相对路径，如 nacos/data）；默认空表示不保留程序目录内数据。</summary>
    public string[] PreserveDirsOnRepair { get; init; } = [];
    /// <summary>外部解释器进程（如系统 JDK 的 java）的命令行必须包含的相对片段（如 target/nacos-server.jar），用于归属判定；空表示只按 exe 路径判定。</summary>
    public string? CommandLineMarker { get; init; }

    public string ExePath(RootContext root) => Path.Combine(root.RootPath, ExeRel.Replace('/', Path.DirectorySeparatorChar));
    public string DirPath(RootContext root) => Path.Combine(root.RootPath, DirName);
    public string DataPath(RootContext root) => Path.Combine(root.RootPath, DataRel.Replace('/', Path.DirectorySeparatorChar));
    public string MainLogPath(RootContext root) => Path.Combine(root.RootPath, MainLogRel.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>四个业务组件 + Erlang 运行时依赖的静态描述。</summary>
public static class Descriptors
{
    public static IReadOnlyList<ComponentDescriptor> Services { get; } =
    [
        new ComponentDescriptor
        {
            Id = "mysql",
            Name = "MySQL",
            Description = "关系数据库",
            DirName = "mysql",
            ExeRel = "mysql/bin/mysqld.exe",
            ProcessNames = ["mysqld"],
            VersionKind = VersionProbeKind.ExeVersion,
            StartKind = StartKind.DirectExe,
            StopKind = StopKind.MysqlAdmin,
            HealthKind = HealthKind.MysqlPing,
            DataRel = "data/mysql",
            MainLogRel = "logs/mysql-error.log",
            PrimaryPortKeyId = "mysql.port",
            AccountUser = "root",
            AccountPassword = "root",
            ConfigFiles = ["mysql/my.ini"],
            ManagedKeys =
            [
                new ManagedKeyDef
                {
                    Id = "mysql.buffer", ComponentId = "mysql", Label = "缓冲池",
                    FileRel = "mysql/my.ini", Format = ConfigFormat.Ini, ConfigKey = "innodb_buffer_pool_size",
                    Section = "mysqld", Kind = "MemoryMB", Suffix = "M", Min = 64, Max = 4096, UnitLabel = "MB",
                    IsMemory = true, EstimateBaseline = 86, EstimateFactor = 1.0,
                },
                new ManagedKeyDef
                {
                    Id = "mysql.performance_schema", ComponentId = "mysql", Label = "性能采集",
                    FileRel = "mysql/my.ini", Format = ConfigFormat.Ini, ConfigKey = "performance_schema",
                    Section = "mysqld", Kind = "Enum", Options = ["OFF", "ON"],
                },
                new ManagedKeyDef
                {
                    Id = "mysql.port", ComponentId = "mysql", Label = "端口",
                    FileRel = "mysql/my.ini", Format = ConfigFormat.Ini, ConfigKey = "port",
                    Kind = "Port", Min = 1024, Max = 65535, AllOccurrences = true,
                    SyncSections = ["mysqld", "client"],
                },
            ],
            PathKeys =
            [
                new() { FileRel = "mysql/my.ini", Format = ConfigFormat.Ini, ConfigKey = "basedir", Section = "mysqld", Expected = r => r.ToSlash(Path.Combine(r.RootPath, "mysql")) },
                new() { FileRel = "mysql/my.ini", Format = ConfigFormat.Ini, ConfigKey = "datadir", Section = "mysqld", Expected = r => r.ToSlash(Path.Combine(r.RootPath, "data", "mysql")) },
                new() { FileRel = "mysql/my.ini", Format = ConfigFormat.Ini, ConfigKey = "log_error", Section = "mysqld", Expected = r => r.ToSlash(Path.Combine(r.RootPath, "logs", "mysql-error.log")) },
            ],
        },
        new ComponentDescriptor
        {
            Id = "redis",
            Name = "Redis",
            Description = "内存缓存（MSYS2 Windows 构建）",
            DirName = "redis",
            ExeRel = "redis/redis-server.exe",
            ProcessNames = ["redis-server"],
            VersionKind = VersionProbeKind.ExeVersion,
            StartKind = StartKind.DirectExe,
            StopKind = StopKind.RedisCli,
            HealthKind = HealthKind.RedisPing,
            StartupTimeoutSec = 30,
            DataRel = "data/redis",
            MainLogRel = "logs/redis.log",
            ConfigFiles = ["redis/db.conf"],
            PrimaryPortKeyId = "redis.port",
            ManagedKeys =
            [
                new ManagedKeyDef
                {
                    Id = "redis.maxmemory", ComponentId = "redis", Label = "数据上限",
                    FileRel = "redis/db.conf", Format = ConfigFormat.Redis, ConfigKey = "maxmemory",
                    Kind = "MemoryMB", Suffix = "mb", Min = 32, Max = 8192, UnitLabel = "MB",
                    IsMemory = true, EstimateBaseline = 13, EstimateFactor = 0.0,
                },
                new ManagedKeyDef
                {
                    Id = "redis.policy", ComponentId = "redis", Label = "淘汰策略",
                    FileRel = "redis/db.conf", Format = ConfigFormat.Redis, ConfigKey = "maxmemory-policy",
                    Kind = "Enum", Options = ["allkeys-lru", "volatile-lru", "allkeys-lfu", "volatile-lfu", "allkeys-random", "volatile-random", "volatile-ttl", "noeviction"],
                },
                new ManagedKeyDef
                {
                    Id = "redis.port", ComponentId = "redis", Label = "端口",
                    FileRel = "redis/db.conf", Format = ConfigFormat.Redis, ConfigKey = "port",
                    Kind = "Port", Min = 1024, Max = 65535,
                },
            ],
            PathKeys =
            [
                new() { FileRel = "redis/db.conf", Format = ConfigFormat.Redis, ConfigKey = "logfile", Expected = r => $"\"{r.ToSlash(Path.Combine(r.RootPath, "logs", "redis.log"))}\"" },
                new() { FileRel = "redis/db.conf", Format = ConfigFormat.Redis, ConfigKey = "dir", Expected = r => $"\"{r.ToSlash(Path.Combine(r.RootPath, "data", "redis"))}\"" },
            ],
        },
        new ComponentDescriptor
        {
            Id = "rabbitmq",
            Name = "RabbitMQ",
            Description = "消息队列（依赖 Erlang 运行时）",
            DirName = "rabbitmq",
            ExeRel = "rabbitmq/sbin/rabbitmq-server.bat",
            ProcessNames = ["erl", "werl"],
            ExtraOwnerDirs = ["erlang"],
            VersionKind = VersionProbeKind.PluginDirectory,
            StartKind = StartKind.RabbitLaunchCmd,
            StopKind = StopKind.RabbitCtl,
            HealthKind = HealthKind.RabbitApi,
            StartupTimeoutSec = 120,
            DataRel = "data/rabbitmq",
            MainLogRel = "logs/rabbitmq/rabbit@localhost.log",
            LogDirRel = "logs/rabbitmq",
            Dependencies = ["erlang"],
            ConfigFiles = ["rabbitmq/rabbitmq.conf", "rabbitmq/enabled_plugins", "rabbitmq/rabbitmq-env-conf.bat"],
            PrimaryPortKeyId = "rabbitmq.port",
            SecondaryPortKeyId = "rabbitmq.mgmt-port",
            AccountUser = "guest",
            AccountPassword = "guest",
            ManagedKeys =
            [
                new ManagedKeyDef
                {
                    Id = "rabbitmq.watermark", ComponentId = "rabbitmq", Label = "内存水位",
                    FileRel = "rabbitmq/rabbitmq.conf", Format = ConfigFormat.Rabbit, ConfigKey = "vm_memory_high_watermark.absolute",
                    Kind = "MemoryMB", Suffix = "MiB", Min = 128, Max = 16384, UnitLabel = "MiB",
                    IsMemory = true, EstimateBaseline = 33, EstimateFactor = 0.28,
                },
                new ManagedKeyDef
                {
                    Id = "rabbitmq.port", ComponentId = "rabbitmq", Label = "AMQP 端口",
                    FileRel = "rabbitmq/rabbitmq.conf", Format = ConfigFormat.Rabbit, ConfigKey = "listeners.tcp.default",
                    Kind = "HostPort", Min = 1024, Max = 65535,
                },
                new ManagedKeyDef
                {
                    Id = "rabbitmq.mgmt-port", ComponentId = "rabbitmq", Label = "管理台端口",
                    FileRel = "rabbitmq/rabbitmq.conf", Format = ConfigFormat.Rabbit, ConfigKey = "management.tcp.port",
                    Kind = "Port", Min = 1024, Max = 65535,
                },
            ],
            PathKeys = [],
        },
        new ComponentDescriptor
        {
            Id = "es",
            Name = "Elasticsearch",
            Description = "搜索引擎（自带 JDK，单节点）",
            DirName = "elasticsearch",
            ExeRel = "elasticsearch/bin/elasticsearch.bat",
            ProcessNames = ["java"],
            VersionKind = VersionProbeKind.JarFileName,
            StartKind = StartKind.ElasticSearchLaunchCmd,
            StopKind = StopKind.TaskKillTree,
            HealthKind = HealthKind.ElasticHealth,
            StartupTimeoutSec = 180,
            DataRel = "data/elasticsearch",
            MainLogRel = "logs/elasticsearch/console.out.log",
            LogDirRel = "logs/elasticsearch",
            ConfigFiles = ["elasticsearch/config/elasticsearch.yml", "elasticsearch/config/jvm.options.d/heap.options"],
            PrimaryPortKeyId = "es.port",
            ManagedKeys =
            [
                new ManagedKeyDef
                {
                    Id = "es.heap", ComponentId = "es", Label = "JVM 堆",
                    FileRel = "elasticsearch/config/jvm.options.d/heap.options", Format = ConfigFormat.Heap, ConfigKey = "-Xms",
                    Kind = "HeapMB", Min = 256, Max = 16384, UnitLabel = "MB",
                    IsMemory = true, EstimateBaseline = 365, EstimateFactor = 1.0, SyncConfigKey = "-Xmx",
                },
                new ManagedKeyDef
                {
                    Id = "es.port", ComponentId = "es", Label = "HTTP 端口",
                    FileRel = "elasticsearch/config/elasticsearch.yml", Format = ConfigFormat.Yaml, ConfigKey = "http.port",
                    Kind = "Port", Min = 1024, Max = 65535,
                },
            ],
            PathKeys =
            [
                new() { FileRel = "elasticsearch/config/elasticsearch.yml", Format = ConfigFormat.Yaml, ConfigKey = "path.data", Expected = r => r.ToSlash(Path.Combine(r.RootPath, "data", "elasticsearch")) },
                new() { FileRel = "elasticsearch/config/elasticsearch.yml", Format = ConfigFormat.Yaml, ConfigKey = "path.logs", Expected = r => r.ToSlash(Path.Combine(r.RootPath, "logs", "elasticsearch")) },
            ],
        },
        new ComponentDescriptor
        {
            Id = "nacos",
            Name = "Nacos",
            Description = "注册发现与配置中心（单机模式，Java 由环境变量提供）",
            DirName = "nacos",
            ExeRel = "nacos/bin/startup.cmd",
            ProcessNames = ["java"],
            CommandLineMarker = "target/nacos-server.jar",
            VersionKind = VersionProbeKind.JarManifest,
            StartKind = StartKind.NacosLaunchCmd,
            StopKind = StopKind.TaskKillTree,
            HealthKind = HealthKind.NacosHealth,
            StartupTimeoutSec = 120,
            DataRel = "data/nacos",
            MainLogRel = "logs/nacos/console.out.log",
            LogDirRel = "nacos/logs",
            PreserveDirsOnRepair = ["nacos/data"],
            ConfigFiles = ["nacos/conf/application.properties", "nacos/conf/middlewareconsole.ini"],
            PrimaryPortKeyId = "nacos.port",
            SecondaryPortKeyId = "nacos.console-port",
            AccountUser = "nacos",
            AccountPassword = "",
            ManagedKeys =
            [
                new ManagedKeyDef
                {
                    Id = "nacos.heap", ComponentId = "nacos", Label = "JVM 堆",
                    FileRel = "nacos/conf/middlewareconsole.ini", Format = ConfigFormat.Ini, ConfigKey = "heap.mb",
                    Kind = "HeapMB", Min = 256, Max = 4096, UnitLabel = "MB",
                    IsMemory = true, EstimateBaseline = 290, EstimateFactor = 1.0,
                },
                new ManagedKeyDef
                {
                    Id = "nacos.port", ComponentId = "nacos", Label = "服务端口",
                    FileRel = "nacos/conf/application.properties", Format = ConfigFormat.Ini, ConfigKey = "nacos.server.main.port",
                    Kind = "Port", Min = 1024, Max = 65535,
                },
                new ManagedKeyDef
                {
                    Id = "nacos.console-port", ComponentId = "nacos", Label = "控制台端口",
                    FileRel = "nacos/conf/application.properties", Format = ConfigFormat.Ini, ConfigKey = "nacos.console.port",
                    Kind = "Port", Min = 1024, Max = 65535,
                },
                new ManagedKeyDef
                {
                    Id = "nacos.storage", ComponentId = "nacos", Label = "存储类型",
                    FileRel = "nacos/conf/application.properties", Format = ConfigFormat.Ini, ConfigKey = "nacos.plugin.datasource-dialect.type",
                    Kind = "Enum", Options = ["derby", "mysql"],
                },
                new ManagedKeyDef
                {
                    Id = "nacos.db.host", ComponentId = "nacos", Label = "MySQL 主机",
                    FileRel = "nacos/conf/middlewareconsole.ini", Format = ConfigFormat.Ini, ConfigKey = "db.host",
                    Kind = "Text", Pattern = "^[^\\s/:?]+$",
                },
                new ManagedKeyDef
                {
                    Id = "nacos.db.port", ComponentId = "nacos", Label = "MySQL 端口",
                    FileRel = "nacos/conf/middlewareconsole.ini", Format = ConfigFormat.Ini, ConfigKey = "db.port",
                    // RemotePort：远程连接端点端口，不参与本地监听端口冲突/保留端口检查。
                    Kind = "RemotePort", Min = 1, Max = 65535,
                },
                new ManagedKeyDef
                {
                    Id = "nacos.db.name", ComponentId = "nacos", Label = "数据库名",
                    FileRel = "nacos/conf/middlewareconsole.ini", Format = ConfigFormat.Ini, ConfigKey = "db.name",
                    Kind = "Text", Pattern = "^[A-Za-z0-9_]+$",
                },
                new ManagedKeyDef
                {
                    Id = "nacos.db.user", ComponentId = "nacos", Label = "MySQL 用户",
                    FileRel = "nacos/conf/application.properties", Format = ConfigFormat.Ini, ConfigKey = "nacos.plugin.datasource.db.user",
                    Kind = "Text", Pattern = "^\\S+$",
                },
                new ManagedKeyDef
                {
                    Id = "nacos.db.password", ComponentId = "nacos", Label = "MySQL 密码",
                    FileRel = "nacos/conf/application.properties", Format = ConfigFormat.Ini, ConfigKey = "nacos.plugin.datasource.db.password",
                    Kind = "Text", AllowEmpty = true, IsPassword = true,
                },
                new ManagedKeyDef
                {
                    Id = "nacos.db.auto-create", ComponentId = "nacos", Label = "自动创建数据库",
                    FileRel = "nacos/conf/middlewareconsole.ini", Format = ConfigFormat.Ini, ConfigKey = "db.auto-create",
                    Kind = "Enum", Options = ["true", "false"],
                },
            ],
            PathKeys = [],
        },
    ];

    /// <summary>RabbitMQ 的运行时依赖（不在服务列表中展示）。</summary>
    public static ComponentDescriptor Erlang { get; } = new()
    {
        Id = "erlang",
        Name = "Erlang/OTP",
        Description = "RabbitMQ 运行时依赖",
        DirName = "erlang",
        ExeRel = "erlang/bin/erl.exe",
        ProcessNames = ["erl", "werl"],
        VersionKind = VersionProbeKind.OtpVersionFile,
        StartKind = StartKind.DirectExe,
        StopKind = StopKind.TaskKillTree,
        HealthKind = HealthKind.None,
        DataRel = "data/rabbitmq",
        MainLogRel = "logs/rabbitmq/rabbit@localhost.log",
    };

    public static IReadOnlyList<ComponentDescriptor> AllWithErlang =>
        [.. Services, Erlang];

    public static ComponentDescriptor? ById(string id) =>
        AllWithErlang.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));

    public static ManagedKeyDef? ManagedKey(string keyId) =>
        Services.SelectMany(s => s.ManagedKeys)
            .FirstOrDefault(k => string.Equals(k.Id, keyId, StringComparison.OrdinalIgnoreCase));

    /// <summary>三档预设（界面数值，MB 口径）。</summary>
    public static readonly Dictionary<string, (double Low, double Default, double Perf)> Presets =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["mysql.buffer"] = (64, 128, 512),
            ["redis.maxmemory"] = (128, 256, 512),
            ["rabbitmq.watermark"] = (256, 512, 1024),
            ["es.heap"] = (256, 512, 1024),
            ["nacos.heap"] = (256, 512, 1024),
            ["mysql.performance_schema"] = (0, 0, 0), // 由枚举单独处理
        };

    public static readonly string[] StartOrder = ["mysql", "redis", "rabbitmq", "es", "nacos"];
    public static readonly string[] StopOrder = ["nacos", "es", "rabbitmq", "mysql", "redis"];

    /// <summary>目标别名（与旧 db.bat 一致）。</summary>
    public static string? ResolveTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Trim().ToLowerInvariant() switch
        {
            "mysql" => "mysql",
            "redis" => "redis",
            "rabbitmq" or "rabbit" or "mq" => "rabbitmq",
            "es" or "elasticsearch" => "es",
            "nacos" => "nacos",
            "erlang" => "erlang",
            "all" => "all",
            _ => null,
        };
    }
}
