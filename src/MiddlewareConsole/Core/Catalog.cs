using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiddlewareConsole.Core;

public sealed class CatalogEntry
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string[] Urls { get; set; } = [];
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    /// <summary>解压后约占用字节（预检用，0 表示按压缩包大小估）。</summary>
    public long UnpackedBytes { get; set; }
    /// <summary>压缩包内顶层目录名，解压时剥离（如 mysql-8.4.13.1-winx64）。null 表示无顶层。</summary>
    public string? StripTopFolder { get; set; }
    /// <summary>落位后主可执行文件相对根路径（布局校验用）。</summary>
    public string ExpectedExeRel { get; set; } = "";
    public string[] Dependencies { get; set; } = [];
    /// <summary>只能引用代码内白名单动作，禁止远程脚本。</summary>
    public string[] PostInstallActions { get; set; } = [];
    public string FileName => Urls.Length > 0 ? Path.GetFileName(new Uri(Urls[0]).AbsolutePath) : $"{Id}.zip";

    public long EstimatedDiskBytes => UnpackedBytes > 0 ? UnpackedBytes : SizeBytes * 3;
}

public sealed class Catalog
{
    public int Schema { get; set; } = 1;
    public List<CatalogEntry> Components { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static readonly string[] AllowedActions =
        ["writeConfig", "initMysql", "createTestDb", "smokeTest"];

    public static string CatalogFile(RootContext root) => Path.Combine(root.AppDir, "catalog.json");

    public CatalogEntry? Find(string id) =>
        Components.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>校验失败抛出带说明的异常（调用方据此拒绝加载）。</summary>
    public void Validate()
    {
        if (Schema != 1) throw new InvalidOperationException($"catalog.json schema={Schema} 不支持（期望 1）");
        if (Components is null || Components.Count == 0) throw new InvalidOperationException("catalog.json 中没有组件条目");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in Components)
        {
            if (c is null) throw new InvalidOperationException("catalog 条目存在空值");
            if (string.IsNullOrWhiteSpace(c.Id)) throw new InvalidOperationException("catalog 条目缺少 id");
            // id 会拼进暂存目录名与跨进程门名，只允许小写字母开头的 slug。
            if (!System.Text.RegularExpressions.Regex.IsMatch(c.Id, "^[a-z][a-z0-9-]*$"))
                throw new InvalidOperationException($"catalog 条目 id 不合法（仅允许 ^[a-z][a-z0-9-]*$）：{c.Id}");
            if (!ids.Add(c.Id)) throw new InvalidOperationException($"catalog 中 id 重复：{c.Id}");
            if (string.IsNullOrWhiteSpace(c.Version)) throw new InvalidOperationException($"catalog {c.Id} 缺少 version");
            if (c.Urls is null || c.Urls.Length == 0) throw new InvalidOperationException($"catalog {c.Id} 缺少 url");
            foreach (var url in c.Urls)
            {
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
                    throw new InvalidOperationException($"catalog {c.Id} 的源不是 HTTPS：{url}");
            }
            // FileName 必须是非空的纯文件名（URL 以 / 结尾会得到空名，下载路径会退化成目录本身）。
            var fileName = c.FileName;
            if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ||
                !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
                fileName.Contains('/') || fileName.Contains('\\'))
                throw new InvalidOperationException($"catalog {c.Id} 的下载源文件名无效（URL 末尾须为具体 zip 文件名）：{c.Urls[0]}");
            if (string.IsNullOrWhiteSpace(c.Sha256) || c.Sha256.Length != 64 || !c.Sha256.All(ch => Uri.IsHexDigit(ch)))
                throw new InvalidOperationException($"catalog {c.Id} 的 sha256 不合法（应为 64 位十六进制）");
            if (c.SizeBytes < 0 || c.UnpackedBytes < 0)
                throw new InvalidOperationException($"catalog {c.Id} 的 sizeBytes/unpackedBytes 不能为负数");
            if (string.IsNullOrWhiteSpace(c.ExpectedExeRel))
                throw new InvalidOperationException($"catalog {c.Id} 缺少 expectedExe");
            var exeRel = c.ExpectedExeRel.Replace('\\', '/');
            var exeSegments = exeRel.Split('/');
            if (exeRel.StartsWith('/') || exeRel.Length >= 2 && exeRel[1] == ':' ||
                exeSegments.Any(s => s is "" or "." or ".."))
                throw new InvalidOperationException($"catalog {c.Id} 的 expectedExe 必须是无穿越的相对路径：{c.ExpectedExeRel}");
            if (c.PostInstallActions is null)
                throw new InvalidOperationException($"catalog {c.Id} 的 postInstallActions 不能为 null");
            foreach (var action in c.PostInstallActions)
            {
                if (action is null || !AllowedActions.Contains(action, StringComparer.Ordinal))
                    throw new InvalidOperationException($"catalog {c.Id} 包含未知安装动作：{action}（仅允许 {string.Join(",", AllowedActions)}）");
            }
        }
        foreach (var c in Components)
        {
            if (c.Dependencies is null)
                throw new InvalidOperationException($"catalog {c.Id} 的 dependencies 不能为 null");
            foreach (var dep in c.Dependencies)
            {
                if (string.Equals(dep, c.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"catalog {c.Id} 不能依赖自身");
                if (!ids.Contains(dep))
                    throw new InvalidOperationException($"catalog {c.Id} 依赖了不存在的组件：{dep}");
            }
        }
    }

    public static Catalog LoadFromFile(string path)
    {
        var json = File.ReadAllText(path, Encoding.UTF8);
        var catalog = JsonSerializer.Deserialize<Catalog>(json, JsonOptions)
                      ?? throw new InvalidOperationException("catalog.json 为空或无法解析");
        catalog.Validate();
        return catalog;
    }

    /// <summary>运行时根有 catalog.json 时用它（并增量补齐内置清单中新出现的组件条目，不覆盖用户已有条目）；否则用随程序分发的默认清单，并在 app\ 下落一份可编辑副本。</summary>
    public static Catalog LoadOrSeed(RootContext root)
    {
        var path = CatalogFile(root);
        if (File.Exists(path))
        {
            var loaded = LoadFromFile(path);
            var missing = DefaultCatalog().Components
                .Where(c => loaded.Find(c.Id) is null).ToList();
            if (missing.Count > 0)
            {
                loaded.Components.AddRange(missing);
                loaded.Validate();
                try
                {
                    var json = JsonSerializer.Serialize(loaded, JsonOptions);
                    AtomicFile.WriteText(path, json, new UTF8Encoding(false));
                }
                catch { /* 回写失败不阻断：本次进程已可用内存中的合并清单 */ }
            }
            return loaded;
        }
        var catalog = DefaultCatalog();
        try
        {
            var json = JsonSerializer.Serialize(catalog, JsonOptions);
            AtomicFile.WriteText(path, json, new UTF8Encoding(false));
        }
        catch { /* 落盘失败不阻断：后续仍可用内存中的默认清单 */ }
        return catalog;
    }

    public static Catalog DefaultCatalog()
    {
        var catalog = new Catalog();
        catalog.Components =
        [
            new CatalogEntry
            {
                Id = "mysql", Version = "8.4.13",
                Urls = ["https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.13.1-winx64.zip"],
                Sha256 = "b96b13299bd0e74deaf543ae77d7aea5dac57bfae24ae30902d8899912a43382",
                SizeBytes = 281355352, UnpackedBytes = 1200000000L,
                StripTopFolder = "mysql-8.4.13.1-winx64",
                ExpectedExeRel = "mysql/bin/mysqld.exe",
                PostInstallActions = ["writeConfig", "initMysql", "smokeTest"],
            },
            new CatalogEntry
            {
                Id = "redis", Version = "8.12.1",
                // 镜像优先（国内 GitHub 代理）、官方 GitHub 兜底；完整性由 SHA256 校验保证。
                Urls =
                [
                    "https://gh-proxy.com/https://github.com/redis-windows/redis-windows/releases/download/8.12.1/Redis-8.12.1-Windows-x64-msys2.zip",
                    "https://ghfast.top/https://github.com/redis-windows/redis-windows/releases/download/8.12.1/Redis-8.12.1-Windows-x64-msys2.zip",
                    "https://github.com/redis-windows/redis-windows/releases/download/8.12.1/Redis-8.12.1-Windows-x64-msys2.zip",
                ],
                Sha256 = "4483fe095a9c72f1f2cded83e219a35e24d54edd2b5e36b25474823b5ba92723",
                SizeBytes = 16071001, UnpackedBytes = 44000000L,
                StripTopFolder = "Redis-8.12.1-Windows-x64-msys2",
                ExpectedExeRel = "redis/redis-server.exe",
                PostInstallActions = ["writeConfig", "smokeTest"],
            },
            new CatalogEntry
            {
                Id = "erlang", Version = "28.5.0.10",
                Urls =
                [
                    "https://gh-proxy.com/https://github.com/erlang/otp/releases/download/OTP-28.5.0.10/otp_win64_28.5.0.10.zip",
                    "https://ghfast.top/https://github.com/erlang/otp/releases/download/OTP-28.5.0.10/otp_win64_28.5.0.10.zip",
                    "https://github.com/erlang/otp/releases/download/OTP-28.5.0.10/otp_win64_28.5.0.10.zip",
                ],
                Sha256 = "efbd81d313d6897fcc902e2deef856d61033ff8ab6a5165211249b6a7c36cec2",
                SizeBytes = 185562430, UnpackedBytes = 490000000L,
                StripTopFolder = null,
                ExpectedExeRel = "erlang/bin/erl.exe",
                PostInstallActions = [],
            },
            new CatalogEntry
            {
                Id = "rabbitmq", Version = "4.4.1",
                Urls =
                [
                    "https://gh-proxy.com/https://github.com/rabbitmq/rabbitmq-server/releases/download/v4.4.1/rabbitmq-server-windows-4.4.1.zip",
                    "https://ghfast.top/https://github.com/rabbitmq/rabbitmq-server/releases/download/v4.4.1/rabbitmq-server-windows-4.4.1.zip",
                    "https://github.com/rabbitmq/rabbitmq-server/releases/download/v4.4.1/rabbitmq-server-windows-4.4.1.zip",
                ],
                Sha256 = "510769c9e0c82e8a86eeb3979d4fcebc3668f332e5dc0cca955b301a2e84fab4",
                SizeBytes = 71410614, UnpackedBytes = 79000000L,
                StripTopFolder = "rabbitmq_server-4.4.1",
                ExpectedExeRel = "rabbitmq/sbin/rabbitmq-server.bat",
                Dependencies = ["erlang"],
                PostInstallActions = ["writeConfig", "smokeTest"],
            },
            new CatalogEntry
            {
                Id = "es", Version = "8.19.2",
                Urls = ["https://artifacts.elastic.co/downloads/elasticsearch/elasticsearch-8.19.2-windows-x86_64.zip"],
                Sha256 = "6776afa105e4c4c9592b1ca89a767a886dd18638686c84703d60b020c0c1ef01",
                SizeBytes = 498060105, UnpackedBytes = 800000000L,
                StripTopFolder = "elasticsearch-8.19.2",
                ExpectedExeRel = "elasticsearch/bin/elasticsearch.bat",
                PostInstallActions = ["writeConfig", "smokeTest"],
            },
            new CatalogEntry
            {
                // 官方包不自带 JDK：运行时经 JAVA_HOME 或 PATH 解析（≥17），见 Templates/Supervisor 的启动校验。
                Id = "nacos", Version = "3.3.1",
                Urls =
                [
                    "https://download.nacos.io/nacos-server/nacos-server-3.3.1.zip",
                    "https://gh-proxy.com/https://github.com/alibaba/nacos/releases/download/3.3.1/nacos-server-3.3.1.zip",
                    "https://github.com/alibaba/nacos/releases/download/3.3.1/nacos-server-3.3.1.zip",
                ],
                Sha256 = "fbbc342f4bb78169b273e4dde5731970ec97d39f8b85b12580895b7cef1cc1b1",
                SizeBytes = 234466789, UnpackedBytes = 248935307,
                StripTopFolder = "nacos",
                ExpectedExeRel = "nacos/bin/startup.cmd",
                PostInstallActions = ["writeConfig", "smokeTest"],
            },
        ];
        catalog.Validate();
        return catalog;
    }
}
