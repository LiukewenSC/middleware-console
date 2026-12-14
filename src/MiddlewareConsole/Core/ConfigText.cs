using System.Text;

namespace MiddlewareConsole.Core;

public enum ConfigFormat
{
    Ini,
    Redis,
    Yaml,
    Rabbit,
    Heap,
}

/// <summary>
/// 配置文本的保真模型：保留注释、顺序、缩进、行内注释、编码/BOM 与换行风格，
/// 只替换目标键的值部分；键缺失时追加到托管块（INI 会写回对应 section）。
/// </summary>
public sealed class ConfigDocument
{
    public ConfigFormat Format { get; }
    public Encoding Encoding { get; private set; }
    public bool HasBom { get; private set; }
    public string Newline { get; private set; } = "\r\n";
    public List<string> Lines { get; private set; } = new();
    public bool EndsWithNewline { get; private set; }

    private ConfigDocument(ConfigFormat format) => Format = format;

    public static ConfigDocument Load(string path, ConfigFormat format)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("配置文件不存在", path);
        return ParseBytes(File.ReadAllBytes(path), format);
    }

    public static ConfigDocument ParseBytes(byte[] bytes, ConfigFormat format)
    {
        var doc = new ConfigDocument(format);
        Encoding enc;
        bool bom;
        int skip = 0;
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) { enc = Encoding.Unicode; bom = true; skip = 2; }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) { enc = Encoding.BigEndianUnicode; bom = true; skip = 2; }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { enc = new UTF8Encoding(false); bom = true; skip = 3; }
        else { enc = new UTF8Encoding(false); bom = false; }
        doc.Encoding = enc;
        doc.HasBom = bom;

        var text = enc.GetString(bytes, skip, bytes.Length - skip);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        doc.Newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        doc.EndsWithNewline = normalized.EndsWith("\n", StringComparison.Ordinal);
        doc.Lines = normalized.Length == 0
            ? new List<string>()
            : new List<string>(normalized.TrimEnd('\n').Split('\n'));
        if (normalized.Length == 0) doc.Lines = new List<string>();
        return doc;
    }

    /// <summary>供测试/模板使用：以指定编码与换行构造。</summary>
    public static ConfigDocument FromText(string text, ConfigFormat format, bool hasBom = false, string? newline = null)
    {
        var doc = new ConfigDocument(format)
        {
            Encoding = new UTF8Encoding(false),
            HasBom = hasBom,
            Newline = newline ?? "\n",
        };
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        doc.EndsWithNewline = normalized.EndsWith("\n", StringComparison.Ordinal);
        doc.Lines = normalized.Length == 0
            ? new List<string>()
            : new List<string>(normalized.TrimEnd('\n').Split('\n'));
        return doc;
    }

    public byte[] ToBytes()
    {
        var text = string.Join(Newline, Lines);
        if (EndsWithNewline && Lines.Count > 0) text += Newline;
        var body = Encoding.GetBytes(text);
        // JVM options 解析器不接受 UTF-8 BOM（ES 会报 "improperly formatted JVM option"），
        // 该格式保存时始终去除 BOM；其余格式按原文件保留 BOM 状态。
        if (!HasBom || Format == ConfigFormat.Heap) return body;
        var preamble = Encoding.GetPreamble();
        if (preamble.Length == 0) preamble = new UTF8Encoding(true).GetPreamble();
        var result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result, 0);
        body.CopyTo(result, preamble.Length);
        return result;
    }

    public void Save(string path) => AtomicFile.WriteBytes(path, ToBytes());

    public string ToText() => Encoding.GetString(ToBytes());

    private readonly record struct Entry(int LineIndex, string Key, int ValueStart, int ValueLength, string Section);

    private List<Entry> ScanEntries()
    {
        var result = new List<Entry>();
        var section = "";
        for (var i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            var trimmedStart = 0;
            while (trimmedStart < line.Length && (line[trimmedStart] == ' ' || line[trimmedStart] == '\t')) trimmedStart++;
            if (trimmedStart >= line.Length) continue;
            var rest = line[trimmedStart..];
            if (rest.StartsWith('#') || rest.StartsWith(';')) continue;

            if (Format == ConfigFormat.Ini && rest.StartsWith('[') && rest.Contains(']'))
            {
                section = rest[1..rest.IndexOf(']')].Trim();
                continue;
            }

            switch (Format)
            {
                case ConfigFormat.Ini:
                case ConfigFormat.Rabbit:
                {
                    var eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    var key = line[..eq].Trim();
                    if (key.Length == 0) continue;
                    var vs = eq + 1;
                    while (vs < line.Length && (line[vs] == ' ' || line[vs] == '\t')) vs++;
                    // 值允许包含空格（例如 basedir=C:/My Projects/mysql）；
                    // 只有空白后的 # / ; 才视为行内注释。
                    var ve = vs;
                    while (ve < line.Length)
                    {
                        if ((line[ve] == '#' || line[ve] == ';') &&
                            (ve == vs || line[ve - 1] == ' ' || line[ve - 1] == '\t'))
                            break;
                        ve++;
                    }
                    while (ve > vs && (line[ve - 1] == ' ' || line[ve - 1] == '\t')) ve--;
                    result.Add(new Entry(i, key, vs, ve - vs, section));
                    break;
                }
                case ConfigFormat.Redis:
                {
                    var parts = SplitToken(line, trimmedStart);
                    if (parts is null) continue;
                    var (key, ks, klen, vs, vlen) = parts.Value;
                    _ = (ks, klen);
                    result.Add(new Entry(i, key, vs, vlen, section));
                    break;
                }
                case ConfigFormat.Yaml:
                {
                    var colon = line.IndexOf(':', trimmedStart);
                    if (colon < 0) continue;
                    var key = line[trimmedStart..colon].Trim();
                    if (key.Length == 0 || key.Contains(' ')) continue;
                    var vs = colon + 1;
                    while (vs < line.Length && line[vs] == ' ') vs++;
                    var ve = line.Length;
                    while (ve > vs && char.IsWhiteSpace(line[ve - 1])) ve--;
                    // 去掉行内注释（空格 + #）
                    var hash = -1;
                    for (var c = vs; c < ve; c++) if (line[c] == '#' && (c == vs || line[c - 1] == ' ')) { hash = c; break; }
                    if (hash >= 0) { ve = hash; while (ve > vs && line[ve - 1] == ' ') ve--; }
                    result.Add(new Entry(i, key, vs, ve - vs, section));
                    break;
                }
                case ConfigFormat.Heap:
                {
                    string? key = rest.StartsWith("-Xms", StringComparison.Ordinal) ? "-Xms"
                        : rest.StartsWith("-Xmx", StringComparison.Ordinal) ? "-Xmx" : null;
                    if (key is null) continue;
                    var vs = trimmedStart + key.Length;
                    var ve = vs;
                    while (ve < line.Length && !char.IsWhiteSpace(line[ve])) ve++;
                    result.Add(new Entry(i, key, vs, ve - vs, section));
                    break;
                }
            }
        }
        return result;
    }

    private static (string Key, int KeyStart, int KeyLen, int ValueStart, int ValueLen)? SplitToken(string line, int start)
    {
        var i = start;
        while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
        if (i == start) return null;
        var key = line[start..i];
        var j = i;
        while (j < line.Length && char.IsWhiteSpace(line[j])) j++;
        if (j >= line.Length) return (key, start, i - start, j, 0);
        var k = j;
        if (line[j] == '"')
        {
            // Redis 的带引号路径可以包含空格：logfile "C:/My Projects/logs/redis.log"
            k = j + 1;
            while (k < line.Length)
            {
                if (line[k] == '\\' && k + 1 < line.Length) { k += 2; continue; }
                if (line[k] == '"') { k++; break; }
                k++;
            }
        }
        else
        {
            while (k < line.Length && !char.IsWhiteSpace(line[k])) k++;
        }
        return (key, start, i - start, j, k - j);
    }

    private List<Entry> Find(string key, string? section)
    {
        return ScanEntries()
            .Where(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase)
                        && (section is null || string.Equals(e.Section, section, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>读取第一个匹配键的原始值（保留引号等原样）。</summary>
    public bool TryGetValue(string key, out string value, string? section = null)
    {
        var hit = Find(key, section).FirstOrDefault();
        if (hit.LineIndex == 0 && Find(key, section).Count == 0) { value = ""; return false; }
        var line = Lines[hit.LineIndex];
        value = hit.ValueLength >= 0 && hit.ValueStart + hit.ValueLength <= line.Length
            ? line.Substring(hit.ValueStart, hit.ValueLength)
            : "";
        return true;
    }

    public List<string> GetAllValues(string key, string? section = null)
    {
        return Find(key, section)
            .Select(e => Lines[e.LineIndex].Substring(e.ValueStart, e.ValueLength))
            .ToList();
    }

    public bool Exists(string key, string? section = null) => Find(key, section).Count > 0;

    /// <summary>定位键所在行（首个匹配），不存在返回 -1。</summary>
    public int FindLineIndex(string key, string? section = null)
    {
        var hits = Find(key, section);
        return hits.Count == 0 ? -1 : hits[0].LineIndex;
    }

    /// <summary>
    /// 只改写值部分。allOccurrences 时改写全部匹配行（如 MySQL port 在 [mysqld] 与 [client] 各一处）。
    /// 键不存在则追加到文件末尾的托管块。
    /// </summary>
    public void SetValue(string key, string encodedValue, bool allOccurrences = false, string? section = null)
    {
        var hits = Find(key, section);
        if (hits.Count == 0)
        {
            AppendManaged(key, encodedValue, section);
            return;
        }
        var targets = allOccurrences ? hits : hits.Take(1).ToList();
        // 从后往前改，避免同一行内的偏移互相影响（不同行互不影响，但保持习惯）。
        foreach (var hit in targets.OrderByDescending(h => h.LineIndex))
        {
            var line = Lines[hit.LineIndex];
            Lines[hit.LineIndex] = line[..hit.ValueStart] + encodedValue + line[(hit.ValueStart + hit.ValueLength)..];
        }
    }

    private void AppendManaged(string key, string encodedValue, string? section = null)
    {
        const string header = "# --- managed by MiddlewareConsole (values below are edited by the UI) ---";

        if (Format == ConfigFormat.Ini && !string.IsNullOrEmpty(section))
        {
            // INI 的键有 section 语义：缺键必须写回对应段，不能直接追加到文件末尾的 [client] 下。
            var headerIndex = -1;
            for (var i = 0; i < Lines.Count; i++)
            {
                var trimmed = Lines[i].TrimStart();
                if (!trimmed.StartsWith('[') || !trimmed.Contains(']')) continue;
                var name = trimmed[1..trimmed.IndexOf(']')].Trim();
                if (string.Equals(name, section, StringComparison.OrdinalIgnoreCase))
                {
                    headerIndex = i;
                    break;
                }
            }

            if (headerIndex >= 0)
            {
                var insertAt = Lines.Count;
                for (var i = headerIndex + 1; i < Lines.Count; i++)
                {
                    if (Lines[i].TrimStart().StartsWith('[')) { insertAt = i; break; }
                }
                var block = new List<string>();
                if (!Lines.Any(l => l.Contains(header, StringComparison.Ordinal))) block.Add(header);
                block.Add($"{key}={encodedValue}");
                Lines.InsertRange(insertAt, block);
            }
            else
            {
                Lines.Add($"[{section}]");
                if (!Lines.Contains(header)) Lines.Add(header);
                Lines.Add($"{key}={encodedValue}");
            }
            EndsWithNewline = true;
            return;
        }

        if (!Lines.Contains(header)) Lines.Add(header);
        Lines.Add(Format switch
        {
            ConfigFormat.Ini => $"{key}={encodedValue}",
            ConfigFormat.Redis => $"{key} {encodedValue}",
            ConfigFormat.Yaml => $"{key}: {encodedValue}",
            ConfigFormat.Rabbit => $"{key} = {encodedValue}",
            ConfigFormat.Heap => $"{key}{encodedValue}",
            _ => $"{key}={encodedValue}",
        });
        EndsWithNewline = true;
    }
}
