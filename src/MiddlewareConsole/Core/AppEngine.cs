using System.Diagnostics;

namespace MiddlewareConsole.Core;

/// <summary>
/// UI 与 CLI 共用的引擎门面：根目录、状态登记、组件清单、配置、监督器、安装器。
/// </summary>
public sealed class AppEngine
{
    public RootContext Root { get; }
    public DevLog Log { get; }
    public AppState State { get; private set; }
    public Catalog Catalog { get; }
    public string? CatalogError { get; }
    public ConfigStore Config { get; }
    public RootManager RootManager { get; }
    public Supervisor Supervisor { get; }
    public Provisioner Provisioner { get; }

    /// <summary>路径待修复被拒绝（或根不可写）时的只读模式。</summary>
    public bool ReadOnly { get; set; }

    public IReadOnlyList<PathRepairEntry> PathPlan { get; private set; } = [];

    /// <summary>state.json 记录的根路径与当前不一致（目录被移动/复制），即使无配置项待改也算搬家。</summary>
    public bool RootMoved =>
        !string.IsNullOrWhiteSpace(State.RootPath) && !RootContext.SamePath(State.RootPath, Root.RootPath);

    private readonly Dictionary<string, (InstallState State, string? Version)> _installInfo =
        new(StringComparer.OrdinalIgnoreCase);
    /// <summary>版本探测缓存：按 exe 签名（长度+修改时间）键控，签名不变不重复跑同步探测（最多 10 秒阻塞）。</summary>
    private readonly Dictionary<string, (string Signature, string? Version)> _probeCache =
        new(StringComparer.OrdinalIgnoreCase);
    private string _installSignature = "";
    private string _stateFileSignature = "";

    private string? ProbeCached(ComponentDescriptor d)
    {
        var signature = FileSignature(d.ExePath(Root));
        if (_probeCache.TryGetValue(d.Id, out var cached) && cached.Signature == signature)
            return cached.Version;
        var version = VersionProbe.Probe(d, Root);
        _probeCache[d.Id] = (signature, version);
        return version;
    }

    public AppEngine(RootContext root)
    {
        Root = root;
        try { root.EnsureLayout(); } catch { /* 不可写根目录由约束检查报告 */ }
        Log = new DevLog(root);
        State = AppState.Load(root);
        ReadOnly = State.SchemaTooNew;

        Catalog catalog;
        string? catalogError = null;
        try { catalog = Catalog.LoadOrSeed(root); }
        catch (Exception ex) { catalogError = ex.Message; catalog = Catalog.DefaultCatalog(); }
        Catalog = catalog;
        CatalogError = catalogError;

        Config = new ConfigStore(root);
        try { Config.Reload(); } catch { }
        RootManager = new RootManager(root, Config, Log);
        Supervisor = new Supervisor(root, Config, Log, () => ReadOnly, d => GetInstallInfo(d),
            RefreshInstallStateIfChanged);
        // 搬家场景：旧根下还在跑的自有进程要能被识别/停止，否则陷入“要修复必须先停、停又停不掉”的死锁。
        Supervisor.LegacyRootPath = RootMoved ? State.RootPath : null;
        Provisioner = new Provisioner(root, Catalog, Supervisor, Log, () => ReadOnly);

        ScanAdoption();
        RefreshPathPlan();
        UpdateRefreshSignatures();
        Log.Info($"MiddlewareConsole 启动，根目录 {Root.RootPath}（state 损坏={State.IsCorrupt}，schema 过高={State.SchemaTooNew}，路径待修复 {PathPlan.Count} 项）");
        if (State.SchemaTooNew)
            Log.Warn($"state.json schema={State.Schema} 高于支持的 {AppState.CurrentSchema}：进入只读模式，不会覆盖该文件");
        else if (State.IsCorrupt)
            Log.Warn($"state.json 损坏（{State.CorruptReason}），已按目录扫描重建登记");
    }

    /// <summary>接管扫描：以“可执行体 + 版本探测”为准登记，绝不改写现有配置。</summary>
    public void ScanAdoption()
    {
        _installInfo.Clear();
        var changed = false;
        foreach (var d in Descriptors.AllWithErlang)
        {
            var exeExists = File.Exists(d.ExePath(Root));
            var registered = State.Components.TryGetValue(d.Id, out var reg);
            if (exeExists)
            {
                var version = ProbeCached(d) ?? reg?.Version;
                InstallState state;
                if (registered && reg!.NeedsRepair) state = InstallState.NeedsRepair;
                else if (version is null) state = InstallState.VersionUnknown;
                else state = InstallState.Installed;

                if (!registered)
                {
                    State.Components[d.Id] = new ComponentRegistration
                    {
                        Version = version,
                        Source = "adopted",
                        Verified = false,
                        NeedsRepair = false,
                        UpdatedAt = DateTimeOffset.Now,
                    };
                    changed = true;
                }
                else if (version is not null && !string.Equals(reg!.Version, version, StringComparison.OrdinalIgnoreCase))
                {
                    reg.Version = version;
                    reg.UpdatedAt = DateTimeOffset.Now;
                    changed = true;
                }
                _installInfo[d.Id] = (state, version);
            }
            else
            {
                _installInfo[d.Id] = (registered ? InstallState.Missing : InstallState.NotInstalled, reg?.Version);
            }
        }
        if (changed) PersistState();
        UpdateRefreshSignatures();
    }

    public (InstallState State, string? Version) GetInstallInfo(ComponentDescriptor d)
    {
        if (_installInfo.TryGetValue(d.Id, out var info)) return info;
        var exists = File.Exists(d.ExePath(Root));
        return (exists ? InstallState.Installed : InstallState.NotInstalled,
            exists ? ProbeCached(d) : null);
    }

    public void RefreshPathPlan()
    {
        try { PathPlan = RootManager.BuildRepairPlan(); } catch { PathPlan = []; }
    }

    private static string FileSignature(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing";
        }
        catch { return "error"; }
    }

    private string ComputeInstallSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var d in Descriptors.AllWithErlang)
        {
            var exe = d.ExePath(Root);
            sb.Append(d.Id).Append('|');
            try
            {
                var fi = new FileInfo(exe);
                sb.Append(fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing");
            }
            catch { sb.Append("error"); }
            sb.Append(';');
        }
        return sb.ToString();
    }

    private string StateFileSignature() => FileSignature(AppState.StateFile(Root));

    private void UpdateRefreshSignatures()
    {
        _installSignature = ComputeInstallSignature();
        _stateFileSignature = StateFileSignature();
    }

    /// <summary>
    /// 轻量检测外部变化（CLI 安装/移除或用户手动替换/删除程序文件）：
    /// 程序 exe 的签名或 state.json 变化时才重载状态并重新扫描接管，避免每秒探测版本。
    /// </summary>
    public void RefreshInstallStateIfChanged()
    {
        var installSig = ComputeInstallSignature();
        var stateSig = StateFileSignature();
        if (string.Equals(installSig, _installSignature, StringComparison.Ordinal) &&
            string.Equals(stateSig, _stateFileSignature, StringComparison.Ordinal))
            return;

        if (!string.Equals(stateSig, _stateFileSignature, StringComparison.Ordinal))
        {
            State = AppState.Load(Root);
            Supervisor.LegacyRootPath = RootMoved ? State.RootPath : null;
        }
        ScanAdoption();
        // 外部进程（如 CLI repair-paths）修好后要能自恢复：重算计划并按当前事实重定只读，
        // 而不是只进不出地置位（否则面板要重启才恢复）。
        RefreshPathPlan();
        ReadOnly = State.SchemaTooNew || PathPlan.Count > 0 || RootMoved;
        UpdateRefreshSignatures();
    }

    public void PersistState()
    {
        if (State.SchemaTooNew)
        {
            Log.Warn($"state.json schema={State.Schema} 高于支持的 {AppState.CurrentSchema}，已跳过写入以保护原文件");
            return;
        }
        try
        {
            State.RootPath ??= Root.RootPath;
            State.Save(Root);
            _stateFileSignature = StateFileSignature();
            _installSignature = ComputeInstallSignature();
        }
        catch (Exception ex) { Log.Warn($"保存 state.json 失败：{ex.Message}"); }
    }

    /// <summary>
    /// 合并最新落盘状态：另一个进程（CLI/GUI）可能在我构造引擎后登记过组件，
    /// 用我的旧快照整份写回会把对方登记冲掉。仅在文件可正常解析且非未来 schema 时合并。
    /// </summary>
    private void MergeLatestStateFromDisk()
    {
        var latest = AppState.Load(Root);
        if (latest.SchemaTooNew || latest.IsCorrupt) return;
        foreach (var (id, reg) in latest.Components)
        {
            if (!State.Components.ContainsKey(id)) State.Components[id] = reg;
        }
        State.RootPath ??= latest.RootPath;
    }

    public ProvisionResult RegisterResult(string id, ProvisionResult result)
    {
        MergeLatestStateFromDisk();
        State.Components[id] = new ComponentRegistration
        {
            Version = result.Version,
            Source = result.Source,
            Verified = result.Verified,
            NeedsRepair = result.NeedsRepair,
            Note = result.Note,
            UpdatedAt = DateTimeOffset.Now,
        };
        PersistState();
        ScanAdoption();
        return result;
    }

    public void Unregister(string id)
    {
        MergeLatestStateFromDisk();
        State.Components.Remove(id);
        PersistState();
        ScanAdoption();
    }

    /// <summary>应用搬家修复（UI 确认后调用）。</summary>
    public void ApplyPathRepair()
    {
        if (State.SchemaTooNew)
            throw new InvalidOperationException(
                $"state.json schema={State.Schema} 高于支持的 {AppState.CurrentSchema}，只读模式下不能修复路径或覆盖状态文件");
        RefreshPathPlan();
        // 持全部组件跨进程门修复：CLI/GUI 另一进程不能在修复途中拉起组件。
        var heldGates = new List<string>();
        try
        {
            foreach (var svc in Descriptors.Services)
            {
                if (!CrossProcessGate.TryEnterComponent(Root.RootPath, svc.Id))
                    throw new InvalidOperationException($"{svc.Name} 正在由另一个进程操作，暂时不能修复路径，请稍候重试");
                heldGates.Add(svc.Id);
            }
            try
            {
                // 活查谓词：RootManager 逐项复查，修复期间有人手动拉起组件立即中止后续改写。
                RootManager.ApplyRepairPlan(PathPlan,
                    () => Supervisor.Refresh().Any(s => s.Runtime == RuntimeState.Running));
            }
            finally
            {
                RefreshPathPlan();
            }
        }
        finally
        {
            foreach (var heldId in heldGates) CrossProcessGate.ExitComponent(Root.RootPath, heldId);
        }
        State.RootPath = Root.RootPath;
        State.IsCorrupt = false;
        PersistState();
        Supervisor.LegacyRootPath = null;
        RefreshPathPlan();
        ReadOnly = State.SchemaTooNew;
        Log.Info("根路径修复完成");
    }

    /// <summary>
    /// 端口保存前冲突检查：同时检查批内重复目标端口、监听占用，以及其他组件的配置端口
    /// （即使对方当前已停止，也要避免以后同时启动时冲突）。
    /// </summary>
    public string? CheckPortConflicts(IReadOnlyList<(string KeyId, double Number, string? Option)> changes)
    {
        var changedPorts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (keyId, number, _) in changes)
        {
            var def = Descriptors.ManagedKey(keyId);
            if (def is null || def.Kind is not ("Port" or "HostPort")) continue;
            changedPorts[keyId] = (int)Math.Round(number);
        }
        if (changedPorts.Count == 0) return null;

        // 保留端口：ES transport.port(9300, 模板硬编码非托管) 与 epmd(4369) 不能被托管端口占用，
        // 否则同进程自冲突或与第二个绿色环境互撞，只能等启动超时才发现。
        foreach (var (keyId, port) in changedPorts)
        {
            if (port is 9300 or 4369)
            {
                var def = Descriptors.ManagedKey(keyId)!;
                return $"{Descriptors.ById(def.ComponentId)?.Name ?? def.ComponentId} {def.Label}：端口 {port} 是保留端口（ES 传输端口/Erlang epmd），请改选其他端口";
            }
        }

        static string ComponentName(ManagedKeyDef def) =>
            Descriptors.ById(def.ComponentId)?.Name ?? def.ComponentId;

        // 1) 同一批修改内不同键不能填同一个端口。
        var duplicates = changedPorts
            .Select(kv => (Def: Descriptors.ManagedKey(kv.Key)!, Port: kv.Value))
            .GroupBy(x => x.Port)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicates is not null)
        {
            var items = duplicates.ToList();
            return $"{ComponentName(items[0].Def)} {items[0].Def.Label} 与 " +
                   $"{ComponentName(items[1].Def)} {items[1].Def.Label} 不能使用相同端口 {duplicates.Key}";
        }

        // 2) 目标端口当前被监听且与当前配置不同。
        var listeners = TcpTable.GetListeners();
        foreach (var keyId in changedPorts.Keys)
        {
            var def = Descriptors.ManagedKey(keyId)!;
            var newPort = changedPorts[keyId];
            var current = Config.GetNumeric(keyId);
            if (current == newPort) continue;
            if (listeners.TryGetValue(newPort, out var pid))
            {
                string? name = null;
                try { using var proc = Process.GetProcessById(pid); name = proc.ProcessName; } catch { }
                return $"{ComponentName(def)} {def.Label}：目标端口 {newPort} 已被 {name ?? "未知进程"}（PID {pid}）占用，请改选其他端口";
            }
        }

        // 3) 不能与其他组件的配置端口（含已停止组件）冲突。
        var allPortKeys = Descriptors.Services
            .SelectMany(s => s.ManagedKeys)
            .Where(k => k.Kind is "Port" or "HostPort")
            .ToList();
        foreach (var keyId in changedPorts.Keys)
        {
            var def = Descriptors.ManagedKey(keyId)!;
            var newPort = changedPorts[keyId];
            foreach (var other in allPortKeys)
            {
                if (string.Equals(other.Id, keyId, StringComparison.OrdinalIgnoreCase)) continue;
                var otherPort = changedPorts.TryGetValue(other.Id, out var proposed)
                    ? proposed
                    : Config.GetNumeric(other.Id);
                if (otherPort != newPort) continue;
                return $"{ComponentName(def)} {def.Label}：目标端口 {newPort} 与 " +
                       $"{ComponentName(other)} 的 {other.Label}（配置端口）冲突，请改选其他端口";
            }
        }
        return null;
    }

    /// <summary>保存托管配置；可选对正在运行的受影响组件重启。</summary>
    public async Task SaveConfigAsync(
        IReadOnlyList<(string KeyId, double Number, string? Option)> changes,
        bool restartAffected,
        IProgress<OperationProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (ReadOnly) throw new InvalidOperationException("当前为只读模式（路径待修复或状态文件版本过高），不能保存配置");
        Config.Reload();
        var conflict = CheckPortConflicts(changes);
        if (conflict is not null) throw new InvalidOperationException(conflict);

        var affected = changes
            .Select(c => Descriptors.ManagedKey(c.KeyId)?.ComponentId)
            .Where(id => id is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        // 持受影响组件的跨进程门完成“检查+落盘”，防止另一进程在窗口期启停/改写同一文件；
        // 重启阶段在门外执行（RestartAsync 自己取门），避免自锁。
        var heldGates = new List<string>();
        HashSet<string>? runningBefore = null;
        try
        {
            foreach (var gateId in affected)
            {
                if (!CrossProcessGate.TryEnterComponent(Root.RootPath, gateId))
                    throw new InvalidOperationException(
                        $"{Descriptors.ById(gateId)?.Name ?? gateId} 正在由另一个进程操作，暂时不能保存配置，请稍候重试");
                heldGates.Add(gateId);
            }

        if (!restartAffected)
        {
            foreach (var (keyId, number, _) in changes)
            {
                var def = Descriptors.ManagedKey(keyId);
                if (def is null || def.Kind is not ("Port" or "HostPort")) continue;
                var newPort = (int)Math.Round(number);
                var current = Config.GetNumeric(keyId);
                if (current == newPort) continue;
                var snap = Supervisor.SnapshotOf(def.ComponentId);
                if (snap.Runtime == RuntimeState.Running || snap.IsBusy)
                {
                    var name = Descriptors.ById(def.ComponentId)?.Name ?? def.ComponentId;
                    throw new InvalidOperationException(
                        $"{name} 正在运行，端口修改需重启后生效，请使用“保存并重启”");
                }
            }
        }

        // 必须在写入新端口前记录哪些组件正在运行：端口改写后仍要用旧进程的 PID/实际端口去停止。
        if (restartAffected)
        {
            runningBefore = affected
                .Where(id => Supervisor.SnapshotOf(id).Runtime == RuntimeState.Running)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        Config.SaveManagedBatch(changes);
        // Nacos：主机/端口/库名以 sidecar 为真源，JDBC URL 由三者拼装同步（URL 本身不作托管键，支持远程 MySQL）。
        if (changes.Any(c => c.KeyId is "nacos.db.host" or "nacos.db.port" or "nacos.db.name"))
        {
            var host = Config.GetOption("nacos.db.host") ?? "127.0.0.1";
            var port = Config.GetNumeric("nacos.db.port") ?? 3306;
            var dbName = Config.GetOption("nacos.db.name") ?? "nacos";
            Config.SyncNacosDatabaseConnection(host, port, dbName);
        }
        }
        finally
        {
            foreach (var heldId in heldGates) CrossProcessGate.ExitComponent(Root.RootPath, heldId);
        }

        if (!restartAffected)
        {
            RefreshPathPlan();
            return;
        }
        // 配置已落盘；逐组件重启，失败收集后统一报告“已保存但重启失败”，不回滚配置、不误报保存失败。
        var restartFailures = new List<string>();
        var cancelled = false;
        foreach (var id in affected)
        {
            if (!runningBefore!.Contains(id)) continue;
            try
            {
                await Supervisor.RestartAsync(id, progress, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                restartFailures.Add($"{Descriptors.ById(id)?.Name ?? id}：重启已取消（配置已保存，组件可能已停止）");
                break;
            }
            catch (Exception ex)
            {
                restartFailures.Add($"{Descriptors.ById(id)?.Name ?? id}：{ex.Message}");
            }
        }
        RefreshPathPlan();
        if (restartFailures.Count > 0)
        {
            var prefix = cancelled ? "配置已保存，但重启被取消：" : "配置已保存，但以下组件重启失败：";
            throw new InvalidOperationException(prefix + string.Join("；", restartFailures));
        }
    }

    /// <summary>按实测基线估算的已安装组件空闲内存总占用（MB）。</summary>
    public long EstimateIdleMB()
    {
        long total = 0;
        foreach (var svc in Descriptors.Services)
        {
            if (!File.Exists(svc.ExePath(Root))) continue; // 未安装组件不计入实际占用估算
            foreach (var key in svc.ManagedKeys.Where(k => k.IsMemory))
            {
                var raw = Config.GetRaw(key.Id);
                var (num, _) = raw is null ? (null, null) : key.Decode(raw);
                var value = num ?? (Descriptors.Presets.TryGetValue(key.Id, out var p) ? p.Default : 0);
                total += (long)Math.Round(key.EstimateBaseline + value * key.EstimateFactor);
            }
        }
        return total;
    }

    public static long MachineMemoryMB()
    {
        try { return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024); }
        catch { return 0; }
    }

    public string ConnectionInfo(ComponentDescriptor d)
    {
        if (!File.Exists(d.ExePath(Root))) return "组件尚未安装";
        var port = Config.GetPort(d.Id);
        if (port is null)
            return "端口配置无效或缺失，请检查配置文件";
        return d.Id switch
        {
            "mysql" => $"jdbc:mysql://127.0.0.1:{port}/test  ·  root/root\r\nmysql -h 127.0.0.1 -P {port} -u root -proot",
            "redis" => $"redis://127.0.0.1:{port}/0  ·  无密码  ·  DB 0-15",
            "rabbitmq" => $"amqp://guest:guest@127.0.0.1:{port}/  ·  管理台 http://127.0.0.1:{Config.GetSecondaryPort(d.Id)?.ToString() ?? "配置无效"}",
            "es" => $"http://127.0.0.1:{port}  ·  无认证  ·  cluster local-dev",
            "nacos" => NacosConnectionInfo(port.Value),
            _ => "",
        };
    }

    private string NacosConnectionInfo(int port)
    {
        var consolePort = Config.GetSecondaryPort("nacos")?.ToString() ?? "-";
        var storage = Config.GetOption("nacos.storage") ?? "derby";
        var storageText = string.Equals(storage, "mysql", StringComparison.OrdinalIgnoreCase)
            ? $"MySQL {Config.GetOption("nacos.db.host") ?? "127.0.0.1"}:{Config.GetNumeric("nacos.db.port") ?? 3306}/{Config.GetOption("nacos.db.name") ?? "nacos"}（自动建库：{Config.GetOption("nacos.db.auto-create") ?? "true"}；移除不删库）"
            : "Derby 内置存储";
        return $"服务端 http://127.0.0.1:{port}/nacos  ·  控制台 http://127.0.0.1:{consolePort}/  ·  管理员 nacos（首次打开控制台初始化密码）\r\n存储：{storageText}";
    }

    public string PortsText(ComponentDescriptor d) => d.Id switch
    {
        "rabbitmq" => $"{Config.GetPort(d.Id)?.ToString() ?? "-"}/{Config.GetSecondaryPort(d.Id)?.ToString() ?? "-"}",
        "es" => $"{Config.GetPort(d.Id)?.ToString() ?? "-"}/9300",
        "nacos" => $"{Config.GetPort(d.Id)?.ToString() ?? "-"}/{Config.GetSecondaryPort(d.Id)?.ToString() ?? "-"}",
        _ => Config.GetPort(d.Id)?.ToString() ?? "-",
    };
}
