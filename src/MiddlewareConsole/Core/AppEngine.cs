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

    public AppEngine(RootContext root)
    {
        Root = root;
        try { root.EnsureLayout(); } catch { /* 不可写根目录由约束检查报告 */ }
        Log = new DevLog(root);
        State = AppState.Load(root);

        Catalog catalog;
        string? catalogError = null;
        try { catalog = Catalog.LoadOrSeed(root); }
        catch (Exception ex) { catalogError = ex.Message; catalog = Catalog.DefaultCatalog(); }
        Catalog = catalog;
        CatalogError = catalogError;

        Config = new ConfigStore(root);
        try { Config.Reload(); } catch { }
        RootManager = new RootManager(root, Config, Log);
        Supervisor = new Supervisor(root, Config, Log, () => ReadOnly, d => GetInstallInfo(d));
        Provisioner = new Provisioner(root, Catalog, Supervisor, Log);

        ScanAdoption();
        RefreshPathPlan();
        Log.Info($"MiddlewareConsole 启动，根目录 {Root.RootPath}（state 损坏={State.IsCorrupt}，路径待修复 {PathPlan.Count} 项）");
        if (State.IsCorrupt)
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
                var version = VersionProbe.Probe(d, Root) ?? reg?.Version;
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
    }

    public (InstallState State, string? Version) GetInstallInfo(ComponentDescriptor d)
    {
        if (_installInfo.TryGetValue(d.Id, out var info)) return info;
        var exists = File.Exists(d.ExePath(Root));
        return (exists ? InstallState.Installed : InstallState.NotInstalled,
            exists ? VersionProbe.Probe(d, Root) : null);
    }

    public void RefreshPathPlan()
    {
        try { PathPlan = RootManager.BuildRepairPlan(); } catch { PathPlan = []; }
    }

    public void PersistState()
    {
        try
        {
            State.RootPath ??= Root.RootPath;
            State.Save(Root);
        }
        catch (Exception ex) { Log.Warn($"保存 state.json 失败：{ex.Message}"); }
    }

    public ProvisionResult RegisterResult(string id, ProvisionResult result)
    {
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
        State.Components.Remove(id);
        PersistState();
        ScanAdoption();
    }

    /// <summary>应用搬家修复（UI 确认后调用）。</summary>
    public void ApplyPathRepair()
    {
        RefreshPathPlan();
        var anyRunning = Supervisor.Refresh().Any(s => s.Runtime == RuntimeState.Running);
        RootManager.ApplyRepairPlan(PathPlan, () => anyRunning);
        State.RootPath = Root.RootPath;
        State.IsCorrupt = false;
        PersistState();
        RefreshPathPlan();
        ReadOnly = false;
        Log.Info("根路径修复完成");
    }

    /// <summary>端口保存前冲突检查：目标端口被监听且不同于当前端口时返回说明。</summary>
    public string? CheckPortConflicts(IReadOnlyList<(string KeyId, double Number, string? Option)> changes)
    {
        var listeners = TcpTable.GetListeners();
        foreach (var (keyId, number, _) in changes)
        {
            var def = Descriptors.ManagedKey(keyId);
            if (def is null || def.Kind is not ("Port" or "HostPort")) continue;
            var newPort = (int)Math.Round(number);
            var current = Config.GetNumeric(keyId);
            if (current == newPort) continue;
            if (listeners.TryGetValue(newPort, out var pid))
            {
                string? name = null;
                try { name = Process.GetProcessById(pid).ProcessName; } catch { }
                return $"{def.Label}：目标端口 {newPort} 已被 {name ?? "未知进程"}（PID {pid}）占用，请改选其他端口";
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
        if (ReadOnly) throw new InvalidOperationException("当前为只读模式（路径待修复），不能保存配置");
        var conflict = CheckPortConflicts(changes);
        if (conflict is not null) throw new InvalidOperationException(conflict);

        Config.SaveManagedBatch(changes);

        if (!restartAffected) return;
        var affected = changes
            .Select(c => Descriptors.ManagedKey(c.KeyId)?.ComponentId)
            .Where(id => id is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();
        foreach (var id in affected)
        {
            var snap = Supervisor.SnapshotOf(id);
            if (snap.Runtime == RuntimeState.Running)
                await Supervisor.RestartAsync(id, progress, ct);
        }
        RefreshPathPlan();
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

    private static int DefaultPort(string id) => id switch
    {
        "mysql" => 3306,
        "redis" => 6379,
        "rabbitmq" => 5672,
        "es" => 9200,
        _ => 0,
    };

    public string ConnectionInfo(ComponentDescriptor d)
    {
        var port = Config.GetPort(d.Id) ?? DefaultPort(d.Id);
        return d.Id switch
        {
            "mysql" => $"jdbc:mysql://127.0.0.1:{port}/test  ·  root/root\r\nmysql -h 127.0.0.1 -P {port} -u root -proot",
            "redis" => $"redis://127.0.0.1:{port}/0  ·  无密码  ·  DB 0-15",
            "rabbitmq" => $"amqp://guest:guest@127.0.0.1:{port}/  ·  管理台 http://127.0.0.1:{Config.GetSecondaryPort(d.Id) ?? 15672}",
            "es" => $"http://127.0.0.1:{port}  ·  无认证  ·  cluster local-dev",
            _ => "",
        };
    }

    public string PortsText(ComponentDescriptor d) => d.Id switch
    {
        "rabbitmq" => $"{Config.GetPort(d.Id) ?? DefaultPort(d.Id)}/{Config.GetSecondaryPort(d.Id) ?? 15672}",
        "es" => $"{Config.GetPort(d.Id) ?? DefaultPort(d.Id)}/9300",
        _ => (Config.GetPort(d.Id) ?? (DefaultPort(d.Id) == 0 ? null : DefaultPort(d.Id)))?.ToString() ?? "-",
    };
}
