namespace MiddlewareConsole.Core;

/// <summary>
/// 从各组件配置文件解析当前端口与托管键（文件是唯一真源），并提供保真保存。
/// </summary>
public sealed class ConfigStore
{
    private readonly RootContext _root;
    private readonly Dictionary<string, ConfigDocument> _docs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

    public ConfigStore(RootContext root) => _root = root;

    /// <summary>解析失败信息（键 id 或文件相对路径 -> 说明）。空表示全部正常。</summary>
    public IReadOnlyDictionary<string, string> Errors => _errors;

    public bool HasErrors => _errors.Count > 0;

    /// <summary>按组件筛选配置错误（键 id 或该组件的配置文件路径）。</summary>
    public IEnumerable<KeyValuePair<string, string>> ErrorsForComponent(ComponentDescriptor component)
    {
        foreach (var kv in _errors)
        {
            var byKey = Descriptors.ManagedKey(kv.Key);
            if (byKey is not null)
            {
                if (string.Equals(byKey.ComponentId, component.Id, StringComparison.OrdinalIgnoreCase))
                    yield return kv;
                continue;
            }
            var rel = kv.Key.Replace('\\', '/');
            if (rel.StartsWith(component.DirName + "/", StringComparison.OrdinalIgnoreCase))
                yield return kv;
        }
    }

    private string Abs(string rel) => Path.Combine(_root.RootPath, rel.Replace('/', Path.DirectorySeparatorChar));

    public ConfigDocument? GetDocument(string fileRel, ConfigFormat format, bool reload = false)
    {
        var key = fileRel.Replace('\\', '/');
        if (!reload && _docs.TryGetValue(key, out var cached)) return cached;
        try
        {
            if (!File.Exists(Abs(fileRel))) return null;
            var doc = ConfigDocument.Load(Abs(fileRel), format);
            _docs[key] = doc;
            _errors.Remove(key);
            return doc;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _errors[key] = ex.Message;
            return null;
        }
    }

    /// <summary>重新读取全部托管文件。返回错误数。</summary>
    public int Reload()
    {
        _docs.Clear();
        _errors.Clear();
        foreach (var svc in Descriptors.Services)
        {
            var installed = File.Exists(svc.ExePath(_root));
            foreach (var key in svc.ManagedKeys)
            {
                if (!File.Exists(Abs(key.FileRel)))
                {
                    if (installed) _errors[key.FileRel] = "配置文件不存在";
                    continue;
                }
                GetDocument(key.FileRel, key.Format, reload: true);
            }
            foreach (var pk in svc.PathKeys)
            {
                if (!File.Exists(Abs(pk.FileRel)))
                {
                    if (installed) _errors[pk.FileRel] = "配置文件不存在";
                    continue;
                }
                GetDocument(pk.FileRel, pk.Format, reload: true);
            }
        }
        // 解码校验：文件在但值非法/越界也算错误，明确暴露而不是用默认值静默启动。
        foreach (var svc in Descriptors.Services)
        {
            foreach (var key in svc.ManagedKeys)
            {
                if (!File.Exists(Abs(key.FileRel))) continue;
                var doc = GetDocument(key.FileRel, key.Format);
                if (doc is null) continue;
                var values = doc.GetAllValues(key.ConfigKey, key.Section);
                if (values.Count == 0)
                {
                    _errors[key.Id] = "配置缺少键 " + key.ConfigKey;
                    continue;
                }
                foreach (var raw in values)
                {
                    if (TryDecodeValid(key, raw, out _, out var error)) continue;
                    _errors[key.Id] = $"配置值无效（{key.ConfigKey}={raw}）：{error}";
                    break;
                }
            }
        }
        return _errors.Count;
    }

    private static bool TryDecodeValid(ManagedKeyDef def, string raw,
        out double? number, out string? error)
    {
        number = null;
        error = null;
        var (decodedNumber, decodedOption) = def.Decode(raw);
        try
        {
            if (def.Kind == "Enum")
            {
                if (decodedOption is null)
                    throw new ArgumentException($"值不在允许范围内：{string.Join(" / ", def.Options ?? [])}");
                def.Validate(0, decodedOption);
                return true;
            }
            if (decodedNumber is null)
                throw new ArgumentException("无法解析数值");
            def.Validate(decodedNumber.Value, null);
            number = decodedNumber;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public string? GetRaw(string keyId)
    {
        var def = Descriptors.ManagedKey(keyId);
        if (def is null) return null;
        var doc = GetDocument(def.FileRel, def.Format);
        if (doc is null) return null;
        return doc.TryGetValue(def.ConfigKey, out var raw, def.Section) ? raw : null;
    }

    /// <summary>端口：从配置文件解析；非法或缺失返回 null（调用方应报告而不是猜）。</summary>
    public int? GetPort(string componentId)
    {
        var svc = Descriptors.ById(componentId);
        var keyId = componentId == "rabbitmq" ? "rabbitmq.port" : svc?.PrimaryPortKeyId;
        if (keyId is null) return null;
        return GetNumeric(keyId);
    }

    public int? GetSecondaryPort(string componentId)
    {
        var svc = Descriptors.ById(componentId);
        if (svc?.SecondaryPortKeyId is null) return null;
        return GetNumeric(svc.SecondaryPortKeyId);
    }

    public int? GetNumeric(string keyId)
    {
        var def = Descriptors.ManagedKey(keyId);
        if (def is null) return null;
        var raw = GetRaw(keyId);
        if (raw is null) return null;
        if (!TryDecodeValid(def, raw, out var num, out _) || num is null) return null;
        return (int)Math.Round(num.Value);
    }

    public string? GetOption(string keyId)
    {
        var def = Descriptors.ManagedKey(keyId);
        if (def is null) return null;
        var raw = GetRaw(keyId);
        if (raw is null) return null;
        return TryDecodeValid(def, raw, out _, out _) ? def.Decode(raw).Option : null;
    }

    /// <summary>当前托管值快照（keyId -> 原始值），供资源页回显。</summary>
    public Dictionary<string, string> SnapshotRaw()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var svc in Descriptors.Services)
        {
            foreach (var key in svc.ManagedKeys)
            {
                var raw = GetRaw(key.Id);
                if (raw is not null) result[key.Id] = raw;
            }
        }
        return result;
    }

    /// <summary>
    /// 批量保存：先全部校验（范围、组件约束），通过后才写入任何文件；
    /// ES 堆的 -Xms/-Xmx 始终写成同一值。
    /// </summary>
    public void SaveManagedBatch(IReadOnlyList<(string KeyId, double Number, string? Option)> changes)
    {
        // 1) 全部校验，不写文件。
        var planned = new List<(ManagedKeyDef Def, string Encoded)>();
        foreach (var (keyId, number, option) in changes)
        {
            var def = Descriptors.ManagedKey(keyId)
                      ?? throw new ArgumentException($"未知托管键 {keyId}");
            def.Validate(number, option);
            planned.Add((def, def.Encode(number, option)));
        }

        // 2) 应用到内存文档。
        var touched = new Dictionary<string, ConfigDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var (def, encoded) in planned)
        {
            var doc = GetDocument(def.FileRel, def.Format, reload: true)
                      ?? throw new InvalidOperationException($"配置文件不存在或不可读：{def.FileRel}（{_errors.GetValueOrDefault(def.FileRel, "")}）");
            doc.SetValue(def.ConfigKey, encoded, def.AllOccurrences, def.Section);
            if (def.SyncConfigKey is not null)
                doc.SetValue(def.SyncConfigKey, encoded, false, def.Section);
            touched[def.FileRel] = doc;
        }

        // 3) 逐个原子写入（每个文件自身保证不半写）。
        foreach (var (fileRel, doc) in touched)
            doc.Save(Abs(fileRel));

        Reload();
    }

    /// <summary>写入单个路径字段（搬家修复用），保真替换。</summary>
    public void SetPathValue(PathKeyDef def, string encodedValue)
    {
        var doc = GetDocument(def.FileRel, def.Format, reload: true)
                  ?? throw new InvalidOperationException($"配置文件不存在：{def.FileRel}");
        doc.SetValue(def.ConfigKey, encodedValue, false, def.Section);
        doc.Save(Abs(def.FileRel));
        Reload();
    }

    /// <summary>读取路径字段当前原始值。</summary>
    public string? GetPathValue(PathKeyDef def)
    {
        var doc = GetDocument(def.FileRel, def.Format);
        if (doc is null) return null;
        return doc.TryGetValue(def.ConfigKey, out var raw, def.Section) ? raw : null;
    }
}
