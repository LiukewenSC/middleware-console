using System.Security.Cryptography;
using System.Text;

namespace MiddlewareConsole.Core;

/// <summary>
/// 运行时根目录：exe 所在目录。所有路径由此推导，不依赖工作目录/环境变量/注册表。
/// </summary>
public sealed class RootContext
{
    public string RootPath { get; }

    public RootContext(string rootPath)
    {
        var full = Path.GetFullPath(rootPath);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // 盘根（如 C:\）不能削成相对路径 "C:"，否则 Combine 会得到相对当前目录的路径。
        var pathRoot = Path.GetPathRoot(full) ?? "";
        RootPath = trimmed.Length < pathRoot.Length ? full : trimmed;
    }

    /// <summary>当前进程 exe 所在目录作为根。</summary>
    public static RootContext FromExecutable() => new(AppContext.BaseDirectory);

    public string AppDir => Combine("app");
    public string DataDir => Combine("data");
    public string LogsDir => Combine("logs");
    public string RunDir => Combine("run");
    public string DownloadsDir => Combine("_downloads");
    public string StagingDir => Combine("_staging");
    public string ToolLogDir => Path.Combine(LogsDir, "middleware-console");

    public string Combine(params string[] parts)
    {
        var all = new string[parts.Length + 1];
        all[0] = RootPath;
        parts.CopyTo(all, 1);
        return Path.Combine(all);
    }

    public string ToSlash(string absolutePath) => absolutePath.Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>创建固定布局中缺失的目录（不触碰已有数据）。</summary>
    public void EnsureLayout()
    {
        foreach (var dir in new[]
                 {
                     AppDir, DataDir, LogsDir, RunDir, DownloadsDir, StagingDir, ToolLogDir,
                     Path.Combine(DataDir, "mysql"), Path.Combine(DataDir, "redis"),
                     Path.Combine(DataDir, "rabbitmq"), Path.Combine(DataDir, "elasticsearch"),
                     Path.Combine(DataDir, "nacos"),
                     Path.Combine(LogsDir, "elasticsearch"), Path.Combine(LogsDir, "rabbitmq"),
                     Path.Combine(LogsDir, "nacos"),
                 })
        {
            Directory.CreateDirectory(dir);
        }
    }

    /// <summary>规范化比较：统一分隔符、去尾斜杠、大小写不敏感。</summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path ?? "";
        var full = path.Replace('/', '\\');
        try { full = Path.GetFullPath(full); } catch { /* 保持原样比较 */ }
        var trimmed = full.TrimEnd('\\');
        var pathRoot = Path.GetPathRoot(full) ?? "";
        return trimmed.Length < pathRoot.Length ? full : trimmed;
    }

    public static bool SamePath(string? a, string? b)
    {
        if (a is null || b is null) return false;
        return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
    }

    public bool IsUnderRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = Normalize(path);
        var r = Normalize(RootPath);
        var prefix = r.EndsWith('\\') ? r : r + "\\";
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 由根路径派生的稳定短哈希（跨进程/重启一致），用于生成该运行时独有的
    /// RabbitMQ 节点名，避免同一台机器上多个绿色环境互相抢 `rabbit@localhost`。
    /// </summary>
    public string StableHash(int hexLength = 8)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(RootPath).ToLowerInvariant()));
        return Convert.ToHexString(bytes)[..hexLength].ToLowerInvariant();
    }
}

/// <summary>原子文件写入：同目录临时文件 + Replace，避免半写文件。</summary>
public static class AtomicFile
{
    public static void WriteBytes(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir ?? ".", $".{Path.GetFileName(path)}.tmp-{Guid.NewGuid():N}");
        try
        {
            // Flush(true) 刷盘后再替换，避免断电/系统崩溃时只有页缓存里的新内容、磁盘上是空洞文件。
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            if (File.Exists(path))
                File.Replace(tmp, path, null);
            else
                File.Move(tmp, path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void WriteText(string path, string text, System.Text.Encoding encoding)
        => WriteBytes(path, encoding.GetBytes(text));
}
