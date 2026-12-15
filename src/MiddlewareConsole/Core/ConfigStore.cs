namespace MiddlewareConsole.Core;

/// <summary>
/// 从各组件配置文件解析当前端口与托管键（文件是唯一真源），并提供保真保存。
/// </summary>
public sealed class ConfigStore
{
    private readonly RootContext _root;
    private Dictionary<string, ConfigDocument> _docs = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>重新读取全部托管文件。返回错误数。中途异常时保留上次解析结果（不清空缓存）。</summary>
    public int Reload()
    {
        var oldDocs = _docs;
        var oldErrors = _errors;
        _docs = new Dictionary<string, ConfigDocument>(StringComparer.OrdinalIgnoreCase);
        _errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            return ReloadCore();
        }
        catch
        {
            _docs = oldDocs;
            _errors = oldErrors;
            throw;
        }
    }

    private int ReloadCore()
    {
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

                // SyncSections：每个 section 都必须有该键（如 MySQL port 的 [mysqld]/[client] 两边）。
                var sections = key.SyncSections is { Length: > 0 } ss ? ss : new[] { key.Section };
                var values = new List<string>();
                foreach (var section in sections)
                {
                    var sectionValues = doc.GetAllValues(key.ConfigKey, section);
                    if (sectionValues.Count == 0)
                    {
                        _errors[key.Id] = key.SyncSections is { Length: > 0 }
                            ? $"配置缺少键 {key.ConfigKey}（[{section}] 段）"
                            : "配置缺少键 " + key.ConfigKey;
                        break;
                    }
                    values.AddRange(sectionValues);
                }
                if (_errors.ContainsKey(key.Id)) continue;

                var decodedForms = new List<string>();
                foreach (var raw in values)
                {
                    if (!TryDecodeValid(key, raw, out var number, out var error))
                    {
                        _errors[key.Id] = $"配置值无效（{key.ConfigKey}={raw}）：{error}";
                        break;
                    }
                    decodedForms.Add(key.Kind == "Enum"
                        ? key.Decode(raw).Option ?? raw
                        : (number?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? raw));
                }
                if (_errors.ContainsKey(key.Id)) continue;

                // 同作用域重复键且值不一致：解析器多为“后值生效”，只认首行会静默失效，必须报错。
                if (decodedForms.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                    _errors[key.Id] = $"配置键 {key.ConfigKey} 在文件中有不一致的重复值（{string.Join(" / ", decodedForms.Distinct(StringComparer.OrdinalIgnoreCase))}），后出现的值生效，请通过界面保存统一";
            }
        }

        // 同步键校验（ES -Xmx）：Reload 此前只看主行，手改 -Xmx 不一致/缺失/越界要到启动才暴露。
        foreach (var svc in Descriptors.Services)
        {
            foreach (var key in svc.ManagedKeys.Where(k => k.SyncConfigKey is not null))
            {
                if (!File.Exists(Abs(key.FileRel))) continue;
                var doc = GetDocument(key.FileRel, key.Format);
                if (doc is null || _errors.ContainsKey(key.Id)) continue;
                var primaryRaw = doc.TryGetValue(key.ConfigKey, out var pr, key.Section) ? pr : null;
                var primary = primaryRaw is null ? (null, null) : key.Decode(primaryRaw);
                var syncValues = doc.GetAllValues(key.SyncConfigKey!, key.Section);
                if (syncValues.Count == 0)
                {
                    _errors[key.Id] = $"配置缺少同步键 {key.SyncConfigKey}（须与 {key.ConfigKey} 同值）";
                    continue;
                }
                foreach (var raw in syncValues)
                {
                    if (!TryDecodeValid(key, raw, out var number, out var error))
                    {
                        _errors[key.Id] = $"同步键 {key.SyncConfigKey} 值无效（{key.SyncConfigKey}={raw}）：{error}";
                        break;
                    }
                    if (primary.Number is not null && number is not null && Math.Abs(primary.Number.Value - number.Value) > 0.001)
                    {
                        _errors[key.Id] = $"同步键不一致：{key.ConfigKey}={primaryRaw}，{key.SyncConfigKey}={raw}，两者必须同值";
                        break;
                    }
                }
            }
        }

        // 跨组件端口：保留端口与已配置重复在加载期就暴露，不等启动超时。
        var configuredPorts = new Dictionary<int, List<ManagedKeyDef>>();
        foreach (var svc in Descriptors.Services)
        {
            foreach (var key in svc.ManagedKeys.Where(k => k.Kind is "Port" or "HostPort"))
            {
                var port = GetNumeric(key.Id);
                if (port is not int p) continue;
                if (p is 9300 or 4369)
                    _errors[key.Id] = $"端口 {p} 是保留端口（ES 传输端口/Erlang epmd），不能作为托管端口";
                if (!configuredPorts.TryGetValue(p, out var owners)) configuredPorts[p] = owners = new List<ManagedKeyDef>();
                owners.Add(key);
            }
        }
        foreach (var (port, owners) in configuredPorts)
        {
            if (owners.Count < 2) continue;
            foreach (var key in owners)
            {
                var others = string.Join("、", owners.Where(o => o.Id != key.Id)
                    .Select(o => $"{Descriptors.ById(o.ComponentId)?.Name ?? o.ComponentId} {o.Label}"));
                _errors[key.Id] = $"端口 {port} 与 {others} 重复";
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
            if (def.Kind == "Text")
            {
                def.Validate(0, decodedOption);
                return true;
            }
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

        // 2) 应用到内存文档。先按文件备份原字节，写入中途失败时恢复已写文件（批量保存事务性）。
        var backups = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileRel in planned.Select(p => p.Def.FileRel).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var abs = Abs(fileRel);
            backups[fileRel] = File.Exists(abs) ? File.ReadAllBytes(abs) : null;
        }
        var touched = new Dictionary<string, ConfigDocument>(StringComparer.OrdinalIgnoreCase);
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (def, encoded) in planned)
            {
                // 同一文件多键必须复用批次内的同一文档：逐键 reload:true 会重新读盘，把先前键的内存改动冲掉，只剩最后一个生效。
                if (!touched.TryGetValue(def.FileRel, out var doc))
                {
                    doc = GetDocument(def.FileRel, def.Format, reload: true)
                          ?? throw new InvalidOperationException($"配置文件不存在或不可读：{def.FileRel}（{_errors.GetValueOrDefault(def.FileRel, "")}）");
                    touched[def.FileRel] = doc;
                }
                var value = encoded;
                if (def.Kind == "HostPort" && doc.TryGetValue(def.ConfigKey, out var currentRaw, def.Section))
                {
                    // 保留已配置的绑定主机（如 0.0.0.0:5672），不要在改端口时静默收紧到回环。
                    var host = currentRaw.Trim().Trim('"');
                    var colon = host.LastIndexOf(':');
                    if (colon > 0 && !host[..colon].Any(char.IsWhiteSpace))
                    {
                        var portPart = encoded[(encoded.LastIndexOf(':') + 1)..];
                        value = $"{host[..colon]}:{portPart}";
                    }
                }
                if (def.SyncSections is { Length: > 0 } syncSections)
                {
                    // 逐 section 同步：已存在则改写全部出现处，缺失则补入该 section（不能只改一边）。
                    foreach (var section in syncSections)
                    {
                        if (doc.Exists(def.ConfigKey, section))
                            doc.SetValue(def.ConfigKey, value, allOccurrences: true, section);
                        else
                            doc.SetValue(def.ConfigKey, value, allOccurrences: false, section);
                    }
                }
                else
                {
                    // 托管键改写全部出现处，避免同文件重复行后值生效导致保存静默失效。
                    doc.SetValue(def.ConfigKey, value, allOccurrences: true, def.Section);
                }
                if (def.SyncConfigKey is not null)
                    doc.SetValue(def.SyncConfigKey, value, allOccurrences: true, def.Section);
                touched[def.FileRel] = doc;
            }

            // 3) 逐个原子写入（每个文件自身保证不半写；跨文件靠上面的备份回滚）。
            foreach (var (fileRel, doc) in touched)
            {
                doc.Save(Abs(fileRel));
                written.Add(fileRel);
            }
        }
        catch
        {
            foreach (var fileRel in written)
            {
                try
                {
                    var abs = Abs(fileRel);
                    if (backups[fileRel] is { } bytes) AtomicFile.WriteBytes(abs, bytes);
                    else if (File.Exists(abs)) File.Delete(abs);
                }
                catch { /* 回滚失败也要把原始异常抛给调用方 */ }
            }
            Reload();
            throw;
        }

        Reload();
    }

    /// <summary>写入单个路径字段（搬家修复用），保真替换。</summary>
    public void SetPathValue(PathKeyDef def, string encodedValue)
    {
        var doc = GetDocument(def.FileRel, def.Format, reload: true)
                  ?? throw new InvalidOperationException($"配置文件不存在：{def.FileRel}");
        // 路径键重复行必须全改：只改首行会让后行旧路径继续生效，搬家修复却自称成功。
        doc.SetValue(def.ConfigKey, encodedValue, allOccurrences: true, def.Section);
        doc.Save(Abs(def.FileRel));
        Reload();
    }

    /// <summary>Nacos 专用同步：页面改主机/端口/数据库名后，由三者拼装 JDBC URL（保留既有参数串；URL 缺失时按官方参数补齐）。</summary>
    public bool SyncNacosDatabaseConnection(string host, int port, string dbName)
    {
        const string fileRel = "nacos/conf/application.properties";
        const string urlKey = "nacos.plugin.datasource.db.url.0";
        var doc = GetDocument(fileRel, ConfigFormat.Ini, reload: true);
        if (doc is null) return false;
        var current = doc.TryGetValue(urlKey, out var c) ? c : null;
        var composed = Templates.ComposeNacosJdbcUrl(host, port, dbName, current);
        if (string.Equals(composed, current, StringComparison.Ordinal)) return false;
        doc.SetValue(urlKey, composed, allOccurrences: true);
        doc.Save(Abs(fileRel));
        Reload();
        return true;
    }

    /// <summary>读取路径字段当前原始值。</summary>
    public string? GetPathValue(PathKeyDef def)
    {
        var doc = GetDocument(def.FileRel, def.Format);
        if (doc is null) return null;
        return doc.TryGetValue(def.ConfigKey, out var raw, def.Section) ? raw : null;
    }
}
