using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MiddlewareConsole.Core;

public enum InstallState { NotInstalled, Installed, VersionUnknown, NeedsRepair, Missing }
public enum RuntimeState { Stopped, Starting, Running, Stopping, Failed, PortConflict }

public sealed record ComponentSnapshot(
    string Id,
    string Name,
    InstallState Install,
    RuntimeState Runtime,
    string? Version,
    int? Port,
    int? Pid,
    string? ProcessName,
    long? MemoryMB,
    string Message,
    bool IsBusy);

public sealed record OperationProgress(string ComponentId, string Stage, string Message, double Percent = -1);

public sealed class SupervisorException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 组件生命周期监督器：1 秒级轻量快照 + 按需健康检查 + 单飞操作。
/// 进程独立于面板存活（不使用 Job Object、不杀子进程树于退出时）。
/// </summary>
public sealed class Supervisor
{
    private readonly RootContext _root;
    private readonly ConfigStore _config;
    private readonly DevLog _log;
    private readonly Func<bool> _isReadOnly;
    private readonly Func<ComponentDescriptor, (InstallState State, string? Version)> _installInfo;
    private readonly Action? _beforeRefresh;
    /// <summary>搬家前的旧根路径（AppEngine 在检测到 RootMoved 时设置），旧根下运行的自有进程据此认领以便停止。</summary>
    public string? LegacyRootPath { get => _legacyRootPath; set => _legacyRootPath = value; }
    private string? _legacyRootPath;

    private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _opsGate = new();
    private readonly Dictionary<string, (RuntimeState State, CancellationTokenSource Cts)> _ops =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public Supervisor(RootContext root, ConfigStore config, DevLog log,
        Func<bool> isReadOnly,
        Func<ComponentDescriptor, (InstallState, string?)> installInfo,
        Action? beforeRefresh = null)
    {
        _root = root;
        _config = config;
        _log = log;
        _isReadOnly = isReadOnly;
        _installInfo = installInfo;
        _beforeRefresh = beforeRefresh;
    }

    public event Action<ComponentSnapshot[]>? SnapshotsChanged;

    private SemaphoreSlim LockFor(string id)
    {
        lock (_opsGate)
        {
            if (!_locks.TryGetValue(id, out var sem))
            {
                sem = new SemaphoreSlim(1, 1);
                _locks[id] = sem;
            }
            return sem;
        }
    }

    /// <summary>finally 中的刷新不能掩盖操作本身的成功/取消结果，失败只记日志。</summary>
    private void RefreshQuietly()
    {
        try { Refresh(); }
        catch (Exception ex) { _log.Warn($"刷新组件快照失败：{ex.Message}"); }
    }

    public bool IsBusy(string id)
    {
        lock (_opsGate) return _ops.ContainsKey(id);
    }

    public void Cancel(string id)
    {
        lock (_opsGate)
        {
            if (_ops.TryGetValue(id, out var op)) op.Cts.Cancel();
        }
    }

    private void SetOp(string id, RuntimeState state, CancellationTokenSource cts)
    {
        lock (_opsGate) _ops[id] = (state, cts);
    }

    private void ClearOp(string id)
    {
        lock (_opsGate)
        {
            if (_ops.TryGetValue(id, out var op)) op.Cts.Dispose();
            _ops.Remove(id);
        }
    }

    private string PidFile(ComponentDescriptor d) =>
        Path.Combine(_root.RunDir, d.Id == "es" ? "elasticsearch.pid" : $"{d.Id}.pid");

    private readonly record struct PidInfo(int? Pid, int? Port, long? StartTicks);

    private PidInfo ReadPidInfo(ComponentDescriptor d)
    {
        try
        {
            var f = PidFile(d);
            if (!File.Exists(f)) return new PidInfo(null, null, null);
            var tokens = File.ReadAllText(f)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int? pid = tokens.Length > 0 && int.TryParse(tokens[0], out var p) ? p : null;
            int? port = tokens.Length > 1 && int.TryParse(tokens[1], out var pt) ? pt : null;
            // 第三行启动时间（新写格式）；旧格式无此项时为 null 不做复用校验（向后兼容）。
            long? startTicks = tokens.Length > 2 && long.TryParse(tokens[2], out var st) ? st : null;
            return new PidInfo(pid, port, startTicks);
        }
        catch { return new PidInfo(null, null, null); }
    }

    private int? SavedPid(ComponentDescriptor d) => ReadPidInfo(d).Pid;

    private void WritePidInfo(ComponentDescriptor d, int pid, int? port)
    {
        try
        {
            Directory.CreateDirectory(_root.RunDir);
            var startTicks = ProcessStartTicks(pid);
            var text = $"{pid}\n{(port is null ? "" : port.Value + "\n")}{(startTicks is null ? "" : startTicks.Value + "\n")}";
            // 原子写：崩溃/断电中途截断的 pid（如 1234 写成 12）会被解析为错误 PID。
            AtomicFile.WriteText(PidFile(d), text, Encoding.ASCII);
        }
        catch { /* PID 文件仅用于端口改写后的归属跟踪与停止兜底 */ }
    }

    private static bool IsProcessAlive(int pid) => Proc.IsAlive(pid);

    /// <summary>纯函数：判断监听进程是否属于本根目录安装的该组件（可单测）。</summary>
    public static bool IsOurProcess(ComponentDescriptor descriptor, RootContext root,
        string? exePath, string? processName, bool pidFileMatches)
        => IsOurProcess(descriptor, root, null, exePath, processName, pidFileMatches, null);

    /// <summary>
    /// 同上，并可认领“遗留根”（搬家前旧根路径）下的自有进程：整目录复制/改名后用新位置 exe 操作时，
    /// 旧进程 exe 在旧根下，没有遗留根判定就既停不了也报不了运行中，会形成死锁。
    /// </summary>
    public static bool IsOurProcess(ComponentDescriptor descriptor, RootContext root, string? legacyRootPath,
        string? exePath, string? processName, bool pidFileMatches)
        => IsOurProcess(descriptor, root, legacyRootPath, exePath, processName, pidFileMatches, null);

    /// <summary>
    /// 带命令行标记的组件（外部 JDK 的 java，如 Nacos）：exe 路径在组件目录外时，再以
    /// 「命令行包含 &lt;根&gt;\&lt;DirName&gt;\&lt;Marker&gt;」判定；命令行可读但不命中则判不属于（防止误认 ES 的 java），
    /// 命令行不可读时以 pid 文件精确命中（调用方已校验启动时间戳）兜底。无标记组件保持原有按路径判定。
    /// </summary>
    public static bool IsOurProcess(ComponentDescriptor descriptor, RootContext root, string? legacyRootPath,
        string? exePath, string? processName, bool pidFileMatches, string? commandLine)
    {
        var bases = new List<string> { root.RootPath };
        if (!string.IsNullOrWhiteSpace(legacyRootPath) &&
            !RootContext.SamePath(legacyRootPath, root.RootPath))
            bases.Add(legacyRootPath);

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var dirs = new[] { descriptor.DirName }.Concat(descriptor.ExtraOwnerDirs);
            var normalizedExe = RootContext.Normalize(exePath);
            foreach (var basePath in bases)
            {
                foreach (var dir in dirs)
                {
                    var prefix = RootContext.Normalize(Path.Combine(basePath, dir)) + "\\";
                    if (normalizedExe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            if (descriptor.CommandLineMarker is null) return false;
            if (!string.IsNullOrWhiteSpace(commandLine))
            {
                // 去引号而非以空格替换：实测命令行是 "…\nacos"\target\nacos-server.jar（引号夹在目录与子路径间）。
                var normCmd = commandLine.Replace("\"", "").Replace('/', '\\');
                var marker = descriptor.CommandLineMarker.Replace('/', '\\');
                foreach (var basePath in bases)
                {
                    var needle = RootContext.Normalize(Path.Combine(basePath, descriptor.DirName)) + "\\" + marker;
                    if (normCmd.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            // 命令行不可读：带标记组件仅信 pid 文件精确命中（时间戳由调用方校验）。
            return pidFileMatches && processName is not null &&
                   descriptor.ProcessNames.Contains(processName, StringComparer.OrdinalIgnoreCase);
        }
        // 拿不到模块路径时，仅当 PID 文件与进程名都对得上才认定为我们的。
        return pidFileMatches && processName is not null &&
               descriptor.ProcessNames.Contains(processName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>实例侧归属判定：当前根 + 遗留根（搬家时由 AppEngine 设置）。</summary>
    private bool IsOurs(ComponentDescriptor d, string? exePath, string? name, bool pidFileMatches, string? commandLine = null) =>
        IsOurProcess(d, _root, _legacyRootPath, exePath, name, pidFileMatches, commandLine);

    private static (string? ExePath, string? Name, long? MemoryMB) InspectProcess(int pid)
    {
        string? path = null;
        string? name = null;
        long? mem = null;
        try
        {
            using var p = Process.GetProcessById(pid);
            try { path = p.MainModule?.FileName; } catch { }
            try { name = p.ProcessName; } catch { }
            try { mem = p.WorkingSet64 / (1024 * 1024); } catch { }
            return (path, name, mem);
        }
        catch { return (path, name, mem); }
    }

    /// <summary>进程启动时间（UTC ticks），PID 文件据此防 PID 复用；读不到返回 null。</summary>
    private static long? ProcessStartTicks(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch { return null; }
    }

    private List<int> FindOwnedProcesses(ComponentDescriptor d)
    {
        if (d.CommandLineMarker is null)
            return Proc.FindOwnedPids(d, _root, _legacyRootPath);

        // 带标记组件（外部 java）：优先 pid 文件定位，避免每次快照都对全机 java 进程读命令行。
        var result = new List<int>();
        var info = ReadPidInfo(d);
        if (info.Pid is int pid && IsProcessAlive(pid) &&
            (info.StartTicks is not long expected || ProcessStartTicks(pid) == expected))
        {
            var (exe, name, _) = InspectProcess(pid);
            if (IsOurs(d, exe, name, pidFileMatches: true, Proc.CommandLineOf(pid)))
                result.Add(pid);
        }
        if (result.Count > 0) return result;

        // 兜底：按进程名扫描并以命令行标记认领（启动期基线、停止残留检查用）。
        foreach (var name in d.ProcessNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    string? path = null;
                    try { path = p.MainModule?.FileName; } catch { }
                    if (IsOurs(d, path, p.ProcessName, pidFileMatches: false, Proc.CommandLineOf(p.Id)))
                        result.Add(p.Id);
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        return result;
    }

    /// <summary>
    /// 组件自身所有进程的工作集合计（不只端口占用进程）：
    /// ES 含启动器 JVM + 服务端 JVM，MySQL 含父/子 mysqld，RabbitMQ 含本根目录 erlang 下的 erl。
    /// </summary>
    private long? ComponentMemoryMB(ComponentDescriptor d)
    {
        var pids = FindOwnedProcesses(d);
        if (pids.Count == 0) return null;
        long total = 0;
        var any = false;
        foreach (var pid in pids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                total += p.WorkingSet64 / (1024 * 1024);
                any = true;
            }
            catch { /* 进程刚退出 */ }
        }
        return any ? total : null;
    }

    private static int? ListenerPortForPid(int pid, int? savedPort, int? configuredPort,
        IReadOnlyDictionary<int, int> listeners)
    {
        if (savedPort is int sp && listeners.TryGetValue(sp, out var spOwner) && spOwner == pid)
            return sp;
        if (configuredPort is int cp && listeners.TryGetValue(cp, out var cpOwner) && cpOwner == pid)
            return cp;
        var owned = new List<int>();
        foreach (var kv in listeners)
            if (kv.Value == pid) owned.Add(kv.Key);
        if (owned.Count == 0) return null;
        // RabbitMQ 管理台/ES transport 通常比主端口大；取最小端口作为主监听端口。
        return owned.Min();
    }

    /// <summary>名称扫描多候选时挑归属进程：优先拥有监听端口的候选，没有时取第一个。</summary>
    public static int PickOwnedCandidate(IReadOnlyList<int> candidates, Func<int, bool> ownsListener)
    {
        foreach (var candidate in candidates)
            if (ownsListener(candidate)) return candidate;
        return candidates[0];
    }

    /// <summary>
    /// 解析本根目录组件当前真实运行进程：优先 PID 文件，其次配置端口监听者，最后按程序路径兜底。
    /// 配置端口在运行中被改掉时仍能定位旧进程，避免组件“丢失”或停止误报成功。
    /// </summary>
    private bool TryResolveOwnedProcess(ComponentDescriptor d, int? configuredPort,
        IReadOnlyDictionary<int, int> listeners, bool includeNameScan,
        out int pid, out int? port, out string? procName, out long? mem)
    {
        pid = 0;
        port = null;
        procName = null;
        mem = null;
        var info = ReadPidInfo(d);

        if (info.Pid is int saved && IsProcessAlive(saved) &&
            // PID 文件带启动时间时必须核对，防进程退出后 PID 被无关同名进程复用被误认成本组件。
            (info.StartTicks is not long expectedStart || ProcessStartTicks(saved) == expectedStart))
        {
            var (exe, name, memory) = InspectProcess(saved);
            if ((exe is not null || name is not null) &&
                IsOurs(d, exe, name, pidFileMatches: true, Proc.CommandLineOf(saved)))
            {
                pid = saved;
                procName = name;
                mem = memory;
                port = ListenerPortForPid(saved, info.Port, configuredPort, listeners);
                return true;
            }
        }

        if (configuredPort is int cp && listeners.TryGetValue(cp, out var ownerPid))
        {
            var (exe, name, memory) = InspectProcess(ownerPid);
            if (IsOurs(d, exe, name, pidFileMatches: info.Pid == ownerPid, Proc.CommandLineOf(ownerPid)))
            {
                pid = ownerPid;
                procName = name;
                mem = memory;
                port = cp;
                return true;
            }
        }

        if (includeNameScan)
        {
            var found = FindOwnedProcesses(d);
            if (found.Count > 0)
            {
                // 多候选时优先监听者（如 ES 服务端 java 而非启动器、Rabbit 服务端 erl 而非 werl 包装）。
                var foundPid = PickOwnedCandidate(found,
                    candidate => ListenerPortForPid(candidate, info.Port, configuredPort, listeners) is not null);
                var (exe, name, memory) = InspectProcess(foundPid);
                pid = foundPid;
                procName = name;
                mem = memory;
                port = ListenerPortForPid(foundPid, info.Port, configuredPort, listeners);
                return true;
            }
        }

        return false;
    }

    /// <summary>轻量刷新全部快照（端口表 + 进程信息 + 配置端口）。</summary>
    public IReadOnlyList<ComponentSnapshot> Refresh()
    {
        try { _beforeRefresh?.Invoke(); } catch { /* 外部状态探测失败不阻断快照 */ }
        try { _config.Reload(); } catch { /* 保持上次解析结果 */ }
        var listeners = TcpTable.GetListeners();
        var snapshots = new List<ComponentSnapshot>();

        foreach (var d in Descriptors.Services)
        {
            InstallState install;
            string? version;
            try { (install, version) = _installInfo(d); }
            catch (Exception ex)
            {
                _log.Warn($"获取 {d.Name} 安装信息失败：{ex.Message}");
                install = InstallState.VersionUnknown;
                version = null;
            }
            var configuredPort = _config.GetPort(d.Id);
            RuntimeState runtime;
            string message;
            int? pid = null;
            int? displayPort = configuredPort;
            string? procName = null;
            long? mem = null;

            lock (_opsGate)
            {
                _ops.TryGetValue(d.Id, out var op);
                if (op.Cts is not null)
                {
                    runtime = op.State;
                    message = op.State == RuntimeState.Starting ? "启动中..." : "停止中...";
                    snapshots.Add(new ComponentSnapshot(d.Id, d.Name, install, runtime, version, configuredPort,
                        null, null, null, message, IsBusy: true));
                    continue;
                }
            }

            if (TryResolveOwnedProcess(d, configuredPort, listeners, includeNameScan: false,
                    out var ownerPid, out var actualPort, out procName, out mem))
            {
                pid = ownerPid;
                displayPort = actualPort ?? configuredPort;
                runtime = RuntimeState.Running;
                mem = ComponentMemoryMB(d) ?? mem;
                var isManagedError = _config.ErrorsForComponent(d).Any();
                if (isManagedError)
                    message = mem is null ? "运行中（配置有误）" : $"运行中 · {mem} MB（配置有误）";
                else
                    message = mem is null ? "运行中" : $"运行中 · {mem} MB";
                if (configuredPort is not null && actualPort is not null && configuredPort != actualPort)
                    message += $" · 配置端口 {configuredPort} 重启后生效";
            }
            else if (configuredPort is not null && listeners.TryGetValue(configuredPort.Value, out var extPid))
            {
                var (_, name, _) = InspectProcess(extPid);
                pid = extPid;
                procName = name;
                runtime = RuntimeState.PortConflict;
                message = $"端口冲突（{name ?? "未知进程"}，PID {extPid}）";
            }
            else
            {
                runtime = RuntimeState.Stopped;
                if (install == InstallState.NotInstalled)
                    message = "未安装";
                else if (install == InstallState.NeedsRepair)
                    message = "已安装但未通过验证，请执行修复";
                else if (_config.ErrorsForComponent(d).Any())
                    message = "配置错误（请查看诊断）";
                else
                    message = "已停止";
            }

            snapshots.Add(new ComponentSnapshot(d.Id, d.Name, install, runtime, version, displayPort,
                pid, procName, mem, message, IsBusy: false));
        }

        try { SnapshotsChanged?.Invoke(snapshots.ToArray()); }
        catch (Exception ex) { _log.Warn($"快照变更事件处理失败：{ex.Message}"); }
        return snapshots;
    }

    /// <summary>服务组件走 Refresh 快照；非服务组件（如 erlang 依赖）合成快照，避免查无此项抛异常。</summary>
    public ComponentSnapshot SnapshotOf(string id)
    {
        var hit = Refresh().FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        if (hit is not null) return hit;
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        InstallState install;
        string? version;
        try { (install, version) = _installInfo(d); }
        catch { install = File.Exists(d.ExePath(_root)) ? InstallState.VersionUnknown : InstallState.NotInstalled; version = null; }
        var listeners = TcpTable.GetListeners();
        var running = TryResolveOwnedProcess(d, null, listeners, includeNameScan: true,
            out var pid, out _, out var procName, out var mem);
        return new ComponentSnapshot(d.Id, d.Name, install,
            running ? RuntimeState.Running : RuntimeState.Stopped, version, null,
            running ? pid : null, procName, mem, running ? "运行中" : install == InstallState.NotInstalled ? "未安装" : "已停止",
            IsBusy: false);
    }

    // ------------------------------------------------------------ 健康检查

    public async Task<bool> CheckHealthAsync(ComponentDescriptor d, CancellationToken ct = default)
    {
        try
        {
            switch (d.HealthKind)
            {
                case HealthKind.MysqlPing:
                {
                    var exe = Path.Combine(d.DirPath(_root), "bin", "mysqladmin.exe");
                    if (_config.GetPort(d.Id) is not int port) return false;
                    var (code, _) = await Proc.RunAsync(Proc.Hidden(exe,
                        ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", d.AccountUser, $"-p{d.AccountPassword}", "ping"]), 10000, ct);
                    return code == 0;
                }
                case HealthKind.RedisPing:
                {
                    var exe = Path.Combine(d.DirPath(_root), "redis-cli.exe");
                    if (_config.GetPort(d.Id) is not int port) return false;
                    var (code, output) = await Proc.RunAsync(Proc.Hidden(exe,
                        ["-h", "127.0.0.1", "-p", port.ToString(), "ping"]), 10000, ct);
                    return code == 0 && output.Contains("PONG", StringComparison.OrdinalIgnoreCase);
                }
                case HealthKind.RabbitApi:
                {
                    if (_config.GetSecondaryPort(d.Id) is not int mgmtPort) return false;
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{mgmtPort}/api/overview");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{d.AccountUser}:{d.AccountPassword}")));
                    using var resp = await Http.SendAsync(req, ct);
                    return resp.IsSuccessStatusCode;
                }
                case HealthKind.ElasticHealth:
                {
                    if (_config.GetPort(d.Id) is not int port) return false;
                    // 服务端等待必须短于客户端 5 秒超时，否则每次轮询都在边界竞态下被自己掐断。
                    using var resp = await Http.GetAsync(
                        $"http://127.0.0.1:{port}/_cluster/health?wait_for_status=yellow&timeout=2s", ct);
                    if (!resp.IsSuccessStatusCode) return false;
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                    return status is "yellow" or "green";
                }
                case HealthKind.NacosHealth:
                {
                    // 3.3.1 实测：GET /nacos/actuator/health 返回 {"status":"UP"}（免认证）；旧 readiness 路径已 404。
                    if (_config.GetPort(d.Id) is not int port) return false;
                    using var resp = await Http.GetAsync($"http://127.0.0.1:{port}/nacos/actuator/health", ct);
                    if (!resp.IsSuccessStatusCode) return false;
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                    return string.Equals(status, "UP", StringComparison.OrdinalIgnoreCase);
                }
                default:
                    return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    // ------------------------------------------------------------ 启动

    /// <summary>解析 env-conf 中的节点名，兼容 set "RABBITMQ_NODENAME=..." 与无引号两种写法。</summary>
    internal static string? ParseRabbitNodeName(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var m = System.Text.RegularExpressions.Regex.Match(line,
                @"RABBITMQ_NODENAME=(?<v>[^\s""]+)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups["v"].Value.Trim();
        }
        return null;
    }

    /// <summary>从 env-conf 读取当前运行时的 RabbitMQ 节点名。</summary>
    private string RabbitNodeName()
    {
        try
        {
            var env = Path.Combine(_root.RootPath, "rabbitmq", "rabbitmq-env-conf.bat");
            if (File.Exists(env))
            {
                var parsed = ParseRabbitNodeName(File.ReadAllLines(env));
                if (parsed is not null) return parsed;
            }
        }
        catch { }
        return "rabbit@localhost";
    }

    /// <summary>解析 Nacos 的 MySQL JDBC URL（托管 URL 的库名段为准绳）。纯函数可单测。</summary>
    internal static (string Host, int Port, string Database) ParseNacosJdbcUrl(string url)
    {
        var m = System.Text.RegularExpressions.Regex.Match(url.Trim().Trim('"'),
            @"^jdbc:mysql://([^/:?]+)(?::([0-9]+))?/([^?]+)");
        if (!m.Success || !int.TryParse(m.Groups[2].Value, out var port)) port = 3306;
        if (!m.Success)
            throw new SupervisorException($"无法解析 Nacos 的 MySQL 连接 URL：{url}");
        return (m.Groups[1].Value, port, m.Groups[3].Value);
    }

    internal static string BuildCreateDatabaseSql(string dbName) =>
        $"CREATE DATABASE IF NOT EXISTS `{dbName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci";

    /// <summary>从 mysql 客户端合并输出（stdout+stderr，含密码警告行）中取第一个整数行。</summary>
    internal static int? ParseMysqlCountOutput(string output) =>
        output.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => int.TryParse(l, out _)) is { } t && int.TryParse(t, out var n) ? n : null;

    internal string? ResolveMysqlExe()
    {
        var local = Path.Combine(_root.RootPath, "mysql", "bin", "mysql.exe");
        return File.Exists(local) ? local : Proc.FindOnPath("mysql.exe");
    }

    /// <summary>
    /// Nacos（MySQL 存储 + 自动建库开）启动前置：连接页面配置的 MySQL 建库（不存在时），
    /// 核心表缺失时才导入官方 schema（官方脚本不保证幂等）。失败快速报错，不等启动超时。
    /// </summary>
    private async Task EnsureNacosMysqlReadyAsync(ComponentDescriptor d, CancellationToken ct)
    {
        if (d.Id != "nacos") return;
        if (!string.Equals(_config.GetOption("nacos.storage"), "mysql", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(_config.GetOption("nacos.db.auto-create"), "false", StringComparison.OrdinalIgnoreCase)) return;

        const string urlKey = "nacos.plugin.datasource.db.url.0";
        var doc = _config.GetDocument("nacos/conf/application.properties", ConfigFormat.Ini);
        if (doc is null || !doc.TryGetValue(urlKey, out var url))
            throw new SupervisorException("Nacos 自动建库中止：缺少 MySQL 连接配置（jdbc url），请在 Nacos 页面确认存储与连接信息后重试");
        var (host, port, dbName) = ParseNacosJdbcUrl(url);
        if (!System.Text.RegularExpressions.Regex.IsMatch(dbName, "^[A-Za-z0-9_]+$"))
            throw new SupervisorException($"Nacos 自动建库中止：数据库名「{dbName}」不合法（仅允许字母数字下划线），请在页面修正后重试");
        var user = _config.GetOption("nacos.db.user") ?? "root";
        var password = _config.GetOption("nacos.db.password") ?? "";
        var mysqlExe = ResolveMysqlExe()
            ?? throw new SupervisorException("Nacos 自动建库中止：找不到 mysql 客户端（本工程 mysql\\bin\\mysql.exe 不存在且 PATH 无 mysql.exe），请先安装本工程 MySQL，或关闭自动建库后手动建库导表");

        static string Tail(string s)
        {
            s = s.Trim();
            return s.Length <= 400 ? s : s[^400..];
        }

        async Task<(int? Code, string Output)> RunMysqlAsync(string[] args, int timeoutMs)
        {
            var psi = Proc.Hidden(mysqlExe, args);
            return await Proc.RunAsync(psi, timeoutMs, ct);
        }

        var create = await RunMysqlAsync(
            ["-h", host, "-P", port.ToString(), "-u", user, $"--password={password}", "-e", BuildCreateDatabaseSql(dbName)], 30000);
        if (create.Code != 0)
            throw new SupervisorException($"Nacos 自动建库失败：连接 MySQL（{host}:{port}）建库未成功（退出码 {create.Code?.ToString() ?? "超时"}）。请确认所配 MySQL 已启动且账号密码正确，或关闭自动建库后手动处理。\r\n{Tail(create.Output)}");

        var check = await RunMysqlAsync(
            ["-h", host, "-P", port.ToString(), "-u", user, $"--password={password}", "-N", "-B", "-e",
             $"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='{dbName}' AND table_name='config_info';"], 30000);
        var parsedCount = ParseMysqlCountOutput(check.Output);
        if (check.Code != 0 || parsedCount is null)
            throw new SupervisorException($"Nacos 自动建库中止：查询库 {dbName} 的表状态失败（退出码 {check.Code?.ToString() ?? "超时"}）。\r\n{Tail(check.Output)}");
        var tableCount = parsedCount.Value;
        if (tableCount > 0)
        {
            _log.Info($"Nacos 自动建库：库 {dbName} 已存在且核心表在，跳过导表");
            return;
        }

        var schema = Path.Combine(d.DirPath(_root), "conf", "mysql-schema.sql");
        if (!File.Exists(schema))
            throw new SupervisorException($"Nacos 自动建库中止：找不到官方 schema 文件 {schema}，请执行修复后重试");
        // 经标准输入喂入 schema（不拼 cmd 命令行，避开引号/重定向符冲突）；密码经 MYSQL_PWD 环境变量。
        var importPsi = Proc.Hidden(mysqlExe,
            ["-h", host, "-P", port.ToString(), "-u", user, dbName]);
        importPsi.Environment["MYSQL_PWD"] = password;
        var import = await Proc.RunAsync(importPsi, 120000, ct, stdinText: await File.ReadAllTextAsync(schema, ct));
        if (import.ExitCode != 0)
            throw new SupervisorException($"Nacos 自动建库失败：导入官方 schema 未成功（退出码 {import.ExitCode?.ToString() ?? "超时"}）。\r\n{Tail(import.Output)}");
        _log.Info($"Nacos 自动建库：已创建库 {dbName} 并导入官方 schema");
    }

    /// <summary>
    /// RabbitMQ 启动前检查 epmd 里是否已有同名节点。同机多个绿色环境默认都用
    /// rabbit@localhost，第二个会直接 duplicate_node_name 退出；这里快速报错，
    /// 避免面板一直等到 120 秒超时。
    /// </summary>
    private async Task EnsureRabbitNodeAvailableAsync(ComponentDescriptor d, CancellationToken ct)
    {
        if (d.Id != "rabbitmq") return;
        var node = RabbitNodeName();
        var local = node.Split('@')[0];
        var erlangHome = Path.Combine(_root.RootPath, "erlang");
        if (!File.Exists(Path.Combine(erlangHome, "bin", "erl.exe")))
            throw new SupervisorException("Erlang 运行时不存在（erlang\\bin\\erl.exe 缺失），请先执行 MiddlewareConsole.exe install rabbitmq 安装依赖，或执行 repair rabbitmq");
        string? epmd;
        try { epmd = Directory.EnumerateFiles(erlangHome, "epmd.exe", SearchOption.AllDirectories).FirstOrDefault(); }
        catch { return; /* 预检只是优化：枚举失败按未检出继续启动，不因它阻断 */ }
        if (epmd is null) return;

        var (code, output) = await Proc.RunAsync(Proc.Hidden(epmd, ["-names"]), 10000, ct);
        if (code != 0) return;
        foreach (var raw in output.Split('\n'))
        {
            var m = System.Text.RegularExpressions.Regex.Match(raw.Trim(),
                @"^name\s+(\S+)\s+at\s+port\s+(\d+)");
            if (!m.Success) continue;
            if (!string.Equals(m.Groups[1].Value, local, StringComparison.OrdinalIgnoreCase)) continue;
            throw new SupervisorException(
                $"RabbitMQ 节点 {node} 已被另一个 Erlang 节点占用（epmd 端口 4369，分布端口 {m.Groups[2].Value}）。\r\n" +
                "通常是另一个绿色环境（例如 C:\\Java\\DB）的 RabbitMQ 还在运行。\r\n" +
                "请先停止那个环境的 RabbitMQ；新安装的环境会自动使用基于根目录生成的独立节点名。");
        }
    }

    /// <summary>cookie 合法字符集：会拼进 .bat 的 set 行，引号/百分号/非 ASCII 会破坏脚本或与节点失配。</summary>
    internal static bool IsValidErlangCookie(string cookie) =>
        System.Text.RegularExpressions.Regex.IsMatch(cookie, "^[A-Za-z0-9_.@-]+$");

    private static string ValidatedCookie(string cookie, string source)
    {
        if (!IsValidErlangCookie(cookie))
            throw new SupervisorException(
                $"Erlang cookie 不合法（来源 {source}）：内容含引号、% 或非 ASCII 字符等不支持的字符，请修正该文件后重试。");
        return cookie;
    }

    internal string CookieValue()
    {
        var dir = Path.Combine(_root.AppDir, "erlang-cookie");
        var file = Path.Combine(dir, ".erlang.cookie");
        if (File.Exists(file))
        {
            var existing = File.ReadAllText(file).Trim();
            if (existing.Length > 0) return ValidatedCookie(existing, file);
        }
        // 接管的旧安装：节点是用 %USERPROFILE%\.erlang.cookie 启动的（Erlang 按环境变量找），
        // 根内文件不存在时先把它当真值采用（停止路径尤其不能凭空生成新 cookie 去碰用旧 cookie 运行的节点）。
        // 注意 GetFolderPath(UserProfile) 走已知文件夹注册表并不读 USERPROFILE 环境变量，必须直读环境变量。
        var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(userProfile))
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var legacy = Path.Combine(userProfile, ".erlang.cookie");
        if (File.Exists(legacy))
        {
            var legacyCookie = File.ReadAllText(legacy).Trim();
            if (legacyCookie.Length > 0)
            {
                ValidatedCookie(legacyCookie, legacy);
                try
                {
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(file, legacyCookie, Encoding.ASCII);
                }
                catch { /* 采用失败不阻断本次启停，返回值仍按旧 cookie */ }
                _log.Info($"Erlang cookie：根内文件缺失，已采用用户目录的旧 cookie 并收敛到 {file}");
                return legacyCookie;
            }
        }
        Directory.CreateDirectory(dir);
        var cookie = "DBDEV-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(file, cookie, Encoding.ASCII);
        return cookie;
    }

    public string ErlangCookieFile => Path.Combine(_root.AppDir, "erlang-cookie", ".erlang.cookie");

    /// <summary>统一启动脚本写入：文件名 {id}-launch.cmd（es 除外沿用 es-launch.cmd），原子写防半截脚本。</summary>
    private string WriteLaunchCmd(ComponentDescriptor d, JavaRuntimeInfo? java = null)
    {
        var logDir = d.Id switch
        {
            "rabbitmq" => Path.Combine(_root.LogsDir, "rabbitmq"),
            "es" => Path.Combine(_root.LogsDir, "elasticsearch"),
            "nacos" => Path.Combine(_root.LogsDir, "nacos"),
            _ => _root.LogsDir,
        };
        Directory.CreateDirectory(logDir);
        Directory.CreateDirectory(_root.RunDir);
        var launcher = Path.Combine(_root.RunDir, d.Id == "es" ? "es-launch.cmd" : $"{d.Id}-launch.cmd");
        var heapMb = d.Id == "nacos" ? (_config.GetNumeric("nacos.heap") ?? 512) : 512;
        AtomicFile.WriteText(launcher,
            LaunchScripts.Build(d, _root, d.Id == "rabbitmq" ? CookieValue() : "", java?.JavaHome ?? "", heapMb), Encoding.ASCII);
        return launcher;
    }

    private int Launch(ComponentDescriptor d, JavaRuntimeInfo? java = null)
    {
        switch (d.StartKind)
        {
            case StartKind.DirectExe when d.Id == "mysql":
            {
                var launcher = WriteLaunchCmd(d);
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
            }
            case StartKind.DirectExe when d.Id == "redis":
            {
                // MSYS2 构建只认相对配置路径，工作目录必须是 redis\。
                var launcher = WriteLaunchCmd(d);
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
            }
            case StartKind.RabbitLaunchCmd:
            {
                var launcher = WriteLaunchCmd(d);
                // 不要把 CWD 设在 rabbitmq\：RabbitMQ 启动的 epmd 会常驻并继承这个 CWD，
                // 导致以后无法删除/替换 rabbitmq 程序目录。启动器内部用 %~dp0 相对路径。
                return Proc.StartDetached(ComSpec(), ["/c", launcher], _root.RootPath);
            }
            case StartKind.ElasticSearchLaunchCmd:
            {
                // ES 的 GC 日志相对 ES_HOME 写 logs/gc.log，启动前确保目录存在。
                Directory.CreateDirectory(Path.Combine(d.DirPath(_root), "logs"));
                var launcher = WriteLaunchCmd(d);
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
            }
            case StartKind.NacosLaunchCmd:
            {
                var launcher = WriteLaunchCmd(d, java);
                // JAVA_HOME 经环境块注入（解析结果可能含中文路径，不能内嵌进 ASCII 启动脚本）。
                var env = java is null
                    ? null
                    : new Dictionary<string, string> { ["JAVA_HOME"] = java.JavaHome };
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root), env);
            }
            default:
                return Proc.StartDetached(d.ExePath(_root), [], d.DirPath(_root));
        }
    }

    private static string ComSpec() =>
        Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private async Task ForceKillTreeAsync(int pid)
    {
        if (!IsProcessAlive(pid)) return;
        try
        {
            await Proc.RunAsync(Proc.Hidden(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                ["/PID", pid.ToString(), "/T", "/F"]), 15000, CancellationToken.None);
        }
        catch { }
        await Task.Delay(300, CancellationToken.None);
    }

    /// <summary>
    /// 启动取消/超时清理：杀掉启动器进程树及本根目录下该组件的残留进程，并清理 PID 文件。
    /// 启动前已存在的自有进程（基线）绝不进处决名单：它们是先前健康运行的实例。
    /// </summary>
    private async Task AbortStartAsync(ComponentDescriptor d, int? launchedPid, IReadOnlyCollection<int>? excludePids = null)
    {
        bool Excluded(int pid) => excludePids is not null && excludePids.Contains(pid);
        var pids = new HashSet<int>();
        if (launchedPid is int lp && !Excluded(lp)) pids.Add(lp);
        foreach (var owned in FindOwnedProcesses(d))
            if (!Excluded(owned)) pids.Add(owned);
        var configuredPort = _config.GetPort(d.Id);
        if (configuredPort is int port)
        {
            var listeners = TcpTable.GetListeners();
            if (listeners.TryGetValue(port, out var owner) && !Excluded(owner))
            {
                var (exe, name, _) = InspectProcess(owner);
                if (IsOurs(d, exe, name, SavedPid(d) == owner, Proc.CommandLineOf(owner))) pids.Add(owner);
            }
        }

        foreach (var pid in pids)
            await ForceKillTreeAsync(pid);

        // 再扫一次残留的组件进程（例如启动器先退出、子进程仍在），同样排除基线。
        foreach (var owned in FindOwnedProcesses(d))
            if (!Excluded(owned)) await ForceKillTreeAsync(owned);

        try { File.Delete(PidFile(d)); } catch { }
    }

    /// <summary>健康探针通过时端口归属校验：监听者必须能认作本次启动的实例，防外来实例被冒认随后被 Stop。</summary>
    private bool IsHealthOwnerOurs(ComponentDescriptor d, int ownerPid, int launchedPid, DateTime launchStartUtc)
    {
        if (ownerPid == launchedPid) return true;
        var (exe, name, _) = InspectProcess(ownerPid);
        if (!string.IsNullOrWhiteSpace(exe))
            return IsOurs(d, exe, name, pidFileMatches: false, Proc.CommandLineOf(ownerPid));
        // 路径不可读时退化为：同名进程且启动时间不早于本次启动（容差对齐 MySQL 父子进程处理）。
        if (name is null || !d.ProcessNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return false;
        var startTicks = ProcessStartTicks(ownerPid);
        return startTicks is long t && t >= launchStartUtc.AddSeconds(-2).Ticks;
    }

    public Task StartAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => StartCoreAsync(id, progress, ct, gateHeld: false);

    /// <summary>供 Provisioner 在已持有该组件跨进程门时调用（避免冒烟启动/停止自锁）。</summary>
    internal Task StartHeldAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => StartCoreAsync(id, progress, ct, gateHeld: true);

    private async Task StartCoreAsync(string id, IProgress<OperationProgress>? progress, CancellationToken ct, bool gateHeld)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        var gateAcquired = false;
        if (!gateHeld)
        {
            if (!CrossProcessGate.TryEnterComponent(_root.RootPath, id))
                throw new SupervisorException($"{d.Name} 正在由另一个进程操作，请稍候");
            gateAcquired = true;
        }
        var sem = LockFor(id);
        try
        {
            if (!await sem.WaitAsync(0, ct)) throw new SupervisorException($"{d.Name} 正在操作中，请稍候");
        }
        catch
        {
            if (gateAcquired) CrossProcessGate.ExitComponent(_root.RootPath, id);
            throw;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int? launchedPid = null;
        DateTime? launcherDeadSince = null;
        var baselineOwned = new HashSet<int>();
        try
        {
            // 先在 SetOp 之前取快照与基线进程（此后 SnapshotOf 会被 Starting 短路），
            // 并尽早置 busy：epmd 预检等前置步骤耗时期间面板也要显示启动中且可取消。
            var snap = SnapshotOf(id);
            baselineOwned = FindOwnedProcesses(d).ToHashSet();
            SetOp(id, RuntimeState.Starting, cts);
            if (_isReadOnly()) throw new SupervisorException("当前为只读模式（路径待修复或状态文件版本过高），不能启动组件");
            if (snap.Runtime == RuntimeState.PortConflict)
                throw new SupervisorException($"{d.Name} 端口 {snap.Port} 被 {snap.ProcessName} (PID {snap.Pid}) 占用");
            if (snap.Runtime == RuntimeState.Running) return;
            if (baselineOwned.Count > 0)
            {
                // PID 文件丢失且配置端口被外部改过时 Refresh（不含名称扫描）会漏检先前实例：
                // 名称扫描找到自有进程就认作已运行，绝不拉起第二个实例再在清理时误杀它。
                var listeners0 = TcpTable.GetListeners();
                var saved0 = ReadPidInfo(d);
                var configuredPort0 = _config.GetPort(id);
                var picked = PickOwnedCandidate(baselineOwned.ToList(),
                    cand => ListenerPortForPid(cand, saved0.Port, configuredPort0, listeners0) is not null);
                WritePidInfo(d, picked, ListenerPortForPid(picked, saved0.Port, configuredPort0, listeners0) ?? configuredPort0);
                progress?.Report(new OperationProgress(id, "running", $"{d.Name} 已在运行", 100));
                _log.Info($"{d.Name} 启动：检测到已运行的自有进程（PID {picked}），直接接管");
                return;
            }
            if (!File.Exists(d.ExePath(_root)))
                throw new SupervisorException($"{d.Name} 未安装");

            var configErrors = _config.ErrorsForComponent(d).Select(kv => kv.Value).ToList();
            if (configErrors.Count > 0)
                throw new SupervisorException($"{d.Name} 配置有误，无法启动：{string.Join("；", configErrors)}");
            if (_config.GetPort(id) is null)
                throw new SupervisorException($"{d.Name} 端口配置缺失或无效，无法启动");
            if (d.HealthKind == HealthKind.RabbitApi && _config.GetSecondaryPort(id) is null)
                throw new SupervisorException($"{d.Name} 管理台端口配置缺失或无效，无法启动");
            // MySQL 数据未初始化时直接启动必然以 ibdata1 错误失败并等满超时：快速拒绝并给出下一步。
            if (d.Id == "mysql" && !Provisioner.IsMysqlDataInitialized(d.DataPath(_root)))
                throw new SupervisorException(
                    "MySQL 数据目录尚未初始化（缺少 ibdata1），上次安装的初始化未完成，不能直接启动。\r\n" +
                    "下一步：确认端口空闲（或在 MySQL 页改用空闲端口），然后执行修复（repair mysql）完成初始化，再启动。");

            JavaRuntimeInfo? javaInfo = null;
            if (d.Id == "nacos")
            {
                // 外部 Java 每次启动复检（JAVA_HOME 可能已变化），不合格直接拒绝、不拉起进程。
                var (info, error) = JavaRuntime.Resolve();
                if (error is not null || info is null)
                    throw new SupervisorException(error ?? "未找到合格的 Java 运行时");
                javaInfo = info;
                if (info.MajorVersion > 21)
                    _log.Warn($"Nacos Java 主版本 {info.MajorVersion} 超出本程序已验证范围（≤21）：{info.JavaExe}");
                _log.Info($"Nacos Java: {info.JavaExe}（主版本 {info.MajorVersion}）");
                await EnsureNacosMysqlReadyAsync(d, cts.Token);
            }

            await EnsureRabbitNodeAvailableAsync(d, cts.Token);

            cts.Token.ThrowIfCancellationRequested();
            progress?.Report(new OperationProgress(id, "starting", $"正在启动 {d.Name}..."));
            _log.Info($"启动 {d.Name}");
            var launchStartUtc = DateTime.UtcNow;
            launchedPid = Launch(d, javaInfo);

            var deadline = DateTime.UtcNow.AddSeconds(d.StartupTimeoutSec);
            while (DateTime.UtcNow < deadline)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (await CheckHealthAsync(d, cts.Token))
                {
                    var port = _config.GetPort(id);
                    var owner = port is int p ? TcpTable.PortOwner(p) : null;
                    if (owner is null && _config.GetSecondaryPort(id) is int sp)
                        owner = TcpTable.PortOwner(sp);
                    if (owner is null)
                    {
                        // 监听表项还没刷出来：下一轮再判，不把来历不明的成功登记为启动成功。
                        await Task.Delay(500, cts.Token);
                        continue;
                    }
                    if (!IsHealthOwnerOurs(d, owner.Value, launchedPid.Value, launchStartUtc))
                    {
                        await AbortStartAsync(d, launchedPid, baselineOwned);
                        throw new SupervisorException(
                            $"{d.Name} 启动失败：端口 {port?.ToString() ?? "-"} 的监听者（PID {owner}）不是本次启动的实例，疑似被其他实例抢占，已中止以免误认");
                    }
                    WritePidInfo(d, owner.Value, port);
                    progress?.Report(new OperationProgress(id, "running", $"{d.Name} 已启动", 100));
                    _log.Info($"{d.Name} 启动成功");
                    return;
                }
                // 启动器秒退且无自有进程出现时快速失败，不必等满 120/180 秒（mysqld 父子、Rabbit werl 等
                // 情况都有自有进程在场，不会误判）。
                if (launchedPid is int lp && !IsProcessAlive(lp) &&
                    FindOwnedProcesses(d).All(baselineOwned.Contains))
                {
                    launcherDeadSince ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - launcherDeadSince.Value > TimeSpan.FromSeconds(5)) break;
                }
                else launcherDeadSince = null;
                await Task.Delay(1000, cts.Token);
            }

            var tail = LogTail(d);
            _log.Warn($"{d.Name} 启动超时。{tail}");
            await AbortStartAsync(d, launchedPid, baselineOwned);
            throw new SupervisorException(
                $"{d.Name} 启动超时（{d.StartupTimeoutSec} 秒未就绪）。日志：{d.MainLogPath(_root)}\r\n" +
                $"下一步：查看下方日志末尾定位原因（常见：端口被占用、配置错误、数据未初始化），确认后重试启动；仍失败可执行修复（repair {d.Id}）。\r\n{tail}");
        }
        catch (OperationCanceledException)
        {
            if (launchedPid is not null)
            {
                try { await AbortStartAsync(d, launchedPid, baselineOwned); } catch { }
            }
            _log.Info($"{d.Name} 启动已取消");
            throw new OperationCanceledException($"{d.Name} 启动已取消", cts.Token);
        }
        finally
        {
            ClearOp(id);
            sem.Release();
            if (gateAcquired) CrossProcessGate.ExitComponent(_root.RootPath, id);
            RefreshQuietly();
        }
    }

    // ------------------------------------------------------------ 停止

    public Task StopAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => StopCoreAsync(id, progress, ct, gateHeld: false);

    /// <summary>供 Provisioner 在已持有该组件跨进程门时调用。</summary>
    internal Task StopHeldAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => StopCoreAsync(id, progress, ct, gateHeld: true);

    private async Task StopCoreAsync(string id, IProgress<OperationProgress>? progress, CancellationToken ct, bool gateHeld)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        var gateAcquired = false;
        if (!gateHeld)
        {
            if (!CrossProcessGate.TryEnterComponent(_root.RootPath, id))
                throw new SupervisorException($"{d.Name} 正在由另一个进程操作，请稍候");
            gateAcquired = true;
        }
        var sem = LockFor(id);
        try
        {
            if (!await sem.WaitAsync(0, ct)) throw new SupervisorException($"{d.Name} 正在操作中，请稍候");
        }
        catch
        {
            if (gateAcquired) CrossProcessGate.ExitComponent(_root.RootPath, id);
            throw;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            SetOp(id, RuntimeState.Stopping, cts);
            progress?.Report(new OperationProgress(id, "stopping", $"正在停止 {d.Name}..."));
            await StopInternalAsync(d, quiet: false, cts.Token);
            progress?.Report(new OperationProgress(id, "stopped", $"{d.Name} 已停止", 100));
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException($"{d.Name} 停止已取消", cts.Token);
        }
        finally
        {
            ClearOp(id);
            sem.Release();
            if (gateAcquired) CrossProcessGate.ExitComponent(_root.RootPath, id);
            RefreshQuietly();
        }
    }

    private async Task StopInternalAsync(ComponentDescriptor d, bool quiet, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var configuredPort = _config.GetPort(d.Id);
        var listeners = TcpTable.GetListeners();

        if (!TryResolveOwnedProcess(d, configuredPort, listeners, includeNameScan: true,
                out var ownerPid, out var port, out _, out _))
        {
            if (configuredPort is int cp && listeners.TryGetValue(cp, out var extPid))
            {
                var (exe, name, _) = InspectProcess(extPid);
                if (!IsOurs(d, exe, name, SavedPid(d) == extPid, Proc.CommandLineOf(extPid)))
                    throw new SupervisorException($"{d.Name} 端口 {cp} 被外部进程占用，拒绝停止");
            }
            try { File.Delete(PidFile(d)); } catch { }
            return;
        }

        if (!quiet) _log.Info($"停止 {d.Name}");
        var gracefulIssued = false;
        var taskkill = Path.Combine(Environment.SystemDirectory, "taskkill.exe");
        try
        {
            switch (d.StopKind)
            {
                case StopKind.MysqlAdmin when port is int mysqlPort:
                {
                    gracefulIssued = true;
                    var exe = Path.Combine(d.DirPath(_root), "bin", "mysqladmin.exe");
                    var (code, output) = await Proc.RunAsync(Proc.Hidden(exe,
                        ["--protocol=tcp", "-h", "127.0.0.1", "-P", mysqlPort.ToString(), "-u", d.AccountUser, $"-p{d.AccountPassword}", "shutdown"]), 30000, ct);
                    EnsureGracefulStopWorked(d, code, output, "mysqladmin shutdown");
                    break;
                }
                case StopKind.RedisCli when port is int redisPort:
                {
                    gracefulIssued = true;
                    var exe = Path.Combine(d.DirPath(_root), "redis-cli.exe");
                    var (code, output) = await Proc.RunAsync(Proc.Hidden(exe,
                        ["-h", "127.0.0.1", "-p", redisPort.ToString(), "shutdown"]), 30000, ct);
                    EnsureGracefulStopWorked(d, code, output, "redis-cli shutdown");
                    break;
                }
                case StopKind.MysqlAdmin:
                case StopKind.RedisCli:
                    // 端口无效/缺失时不猜默认端口，直接走强制结束兜底。
                    break;
                case StopKind.RabbitCtl:
                {
                    gracefulIssued = true;
                    var psi = Proc.Hidden(ComSpec(),
                        ["/c", Path.Combine(d.DirPath(_root), "sbin", "rabbitmqctl.bat"), "stop"], d.DirPath(_root));
                    psi.Environment["ERLANG_HOME"] = Path.Combine(_root.RootPath, "erlang");
                    psi.Environment["RABBITMQ_BASE"] = Path.Combine(_root.DataDir, "rabbitmq");
                    psi.Environment["RABBITMQ_CONF_ENV_FILE"] = Path.Combine(d.DirPath(_root), "rabbitmq-env-conf.bat");
                    psi.Environment["RABBITMQ_ERLANG_COOKIE"] = CookieValue();
                    var (code, output) = await Proc.RunAsync(psi, 60000, ct);
                    EnsureGracefulStopWorked(d, code, output, "rabbitmqctl stop");
                    break;
                }
                case StopKind.TaskKillTree:
                {
                    gracefulIssued = true;
                    await Proc.RunAsync(Proc.Hidden(taskkill,
                        ["/PID", ownerPid.ToString(), "/T"]), 30000, ct);
                    await Task.Delay(2000, ct);
                    var stillListening = port is int esPort && TcpTable.PortOwner(esPort) == ownerPid;
                    if (IsProcessAlive(ownerPid) || stillListening)
                    {
                        await Proc.RunAsync(Proc.Hidden(taskkill,
                            ["/PID", ownerPid.ToString(), "/T", "/F"]), 30000, ct);
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (SupervisorException) { throw; }
        catch (Exception ex) { _log.Warn($"停止 {d.Name} 命令异常：{ex.Message}"); }

        ct.ThrowIfCancellationRequested();
        if (!gracefulIssued)
        {
            await ForceKillTreeAsync(ownerPid);
        }
        else
        {
            var deadline = DateTime.UtcNow.AddSeconds(25);
            // 只等自有进程释放端口：期间外来进程抢了端口不该让 Stop 白等满 25 秒。
            while (DateTime.UtcNow < deadline && port is int p && TcpTable.PortOwner(p) == ownerPid)
                await Task.Delay(500, ct);

            // 端口释放不等于进程退出：MySQL 关闭时要等文件句柄真正释放，否则紧接着的重启会报 ibdata1 must be writable。
            await WaitProcessExitAsync(ownerPid, TimeSpan.FromSeconds(20), ct);

            if (IsProcessAlive(ownerPid))
            {
                var (p2, n2, _) = InspectProcess(ownerPid);
                if (IsOurs(d, p2, n2, SavedPid(d) == ownerPid, Proc.CommandLineOf(ownerPid)))
                {
                    await Proc.RunAsync(Proc.Hidden(taskkill,
                        ["/PID", ownerPid.ToString(), "/T", "/F"]), 30000, CancellationToken.None);
                    await Task.Delay(2000, CancellationToken.None);
                }
            }
        }

        var settleDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < settleDeadline)
        {
            var alive = IsProcessAlive(ownerPid);
            var portBusy = port is int p4 && TcpTable.PortOwner(p4) == ownerPid;
            if (!alive && !portBusy) break;
            await Task.Delay(200, ct);
        }

        if (IsProcessAlive(ownerPid))
        {
            var (p5, n5, _) = InspectProcess(ownerPid);
            if (IsOurs(d, p5, n5, pidFileMatches: true, Proc.CommandLineOf(ownerPid)))
                throw new SupervisorException($"{d.Name} 停止失败，进程 PID {ownerPid} 仍在运行");
        }

        if (port is int p6 && TcpTable.PortOwner(p6) is int stillOwner)
        {
            var (p7, n7, _) = InspectProcess(stillOwner);
            if (IsOurs(d, p7, n7, SavedPid(d) == stillOwner, Proc.CommandLineOf(stillOwner)))
                throw new SupervisorException($"{d.Name} 停止失败，端口 {p6} 仍被占用");
        }

        // 残留清扫：主进程已退但兄弟进程（ES 启动器 JVM、Rabbit werl 等）还活着时不能报告已停止。
        {
            var residualDeadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < residualDeadline)
            {
                var residuals = FindOwnedProcesses(d).Where(pid => pid != ownerPid).ToList();
                if (residuals.Count == 0) break;
                await Task.Delay(300, ct);
            }
            var remaining = FindOwnedProcesses(d).Where(pid => pid != ownerPid).ToList();
            if (remaining.Count > 0)
                throw new SupervisorException(
                    $"{d.Name} 停止失败：主进程已退出，但仍有残留自有进程（PID {string.Join(",", remaining)}），请再次执行停止");
        }

        try { File.Delete(PidFile(d)); } catch { }
        if (!quiet) _log.Info($"{d.Name} 已停止");
    }

    /// <summary>
    /// 优雅停止命令（mysqladmin/redis-cli/rabbitmqctl shutdown）退出码必须为 0：
    /// 密码/cookie 错误时命令非零退出，继续往下走会强杀健康进程。失败抛错并保留 PID 文件供重试。
    /// </summary>
    private void EnsureGracefulStopWorked(ComponentDescriptor d, int? code, string output, string tool)
    {
        if (code == 0) return;
        var tail = output.Trim();
        if (tail.Length > 400) tail = tail[^400..];
        _log.Warn($"停止 {d.Name} 的 {tool} 返回退出码 {code?.ToString() ?? "超时"}：{tail}");
        throw new SupervisorException(
            $"{d.Name} 停止命令未生效（{tool} 退出码 {code?.ToString() ?? "超时"}），已中止强制终止以免误杀健康进程。\r\n" +
            (tail.Length > 0 ? tail + "\r\n" : "") +
            "请检查组件账号/cookie 配置后重试停止。");
    }

    private static async Task WaitProcessExitAsync(int pid, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (p.HasExited) break;
            }
            catch (ArgumentException) { break; } // 进程已退出
            catch { break; }
            await Task.Delay(300, ct);
        }
    }

    public async Task RestartAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        // 持跨进程门跨越停→启全程，别的进程不能在间隙里插入安装/启动（进程内信号量仍由每次_core 取得）。
        if (!CrossProcessGate.TryEnterComponent(_root.RootPath, id))
            throw new SupervisorException($"{d.Name} 正在由另一个进程操作，请稍候");
        try
        {
            await StopHeldAsync(id, progress, ct);
            await StartHeldAsync(id, progress, ct);
        }
        finally
        {
            CrossProcessGate.ExitComponent(_root.RootPath, id);
        }
    }

    // ------------------------------------------------------------ 全部启停

    public Task<IReadOnlyList<(string Id, bool Ok, string Message)>> StartAllAsync(
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default,
        IReadOnlyCollection<string>? skipIds = null)
        => RunSequentialAsync(Descriptors.StartOrder, "全部启动中", "已启动", skipIds, async id =>
        {
            var d = Descriptors.ById(id)!;
            if (!File.Exists(d.ExePath(_root))) return "未安装";
            await StartAsync(id, progress, ct);
            return null;
        }, ct);

    public Task<IReadOnlyList<(string Id, bool Ok, string Message)>> StopAllAsync(
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
        => RunSequentialAsync(Descriptors.StopOrder, "全部停止中", "已停止", null, async id =>
        {
            await StopAsync(id, progress, ct);
            return null;
        }, ct);

    /// <summary>全部启停共用逐个执行：skipIds 静默跳过，action 返回非空字符串表示该项失败原因。</summary>
    private async Task<IReadOnlyList<(string Id, bool Ok, string Message)>> RunSequentialAsync(
        IReadOnlyList<string> order,
        string logPrefix,
        string okMessage,
        IReadOnlyCollection<string>? skipIds,
        Func<string, Task<string?>> action,
        CancellationToken ct)
    {
        var results = new List<(string, bool, string)>();
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var id in order)
            {
                ct.ThrowIfCancellationRequested();
                if (skipIds is not null && skipIds.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                var d = Descriptors.ById(id)!;
                try
                {
                    var failure = await action(id);
                    results.Add(failure is null ? (id, true, okMessage) : (id, false, failure));
                    if (failure is not null) _log.Warn($"{logPrefix} {d.Name} 失败：{failure}");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    results.Add((id, false, ex.Message));
                    _log.Warn($"{logPrefix} {d.Name} 失败：{ex.Message}");
                }
            }
            return results;
        }
        finally
        {
            RefreshQuietly();
        }
    }

    // ------------------------------------------------------------ 日志

    public string LogTail(ComponentDescriptor d, int lines = 20)
    {
        var sb = new StringBuilder();
        try
        {
            var main = d.MainLogPath(_root);
            if (File.Exists(main))
            {
                var tail = ReadTailLines(main, lines);
                if (tail.Length > 0) sb.AppendLine($"---- {main} ----").Append(tail);
            }
            if (d.LogDirRel is not null)
            {
                var dir = Path.Combine(_root.RootPath, d.LogDirRel.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(dir))
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*.log")
                                 .OrderByDescending(f => File.GetLastWriteTime(f)).Take(2))
                    {
                        var tail = ReadTailLines(f, lines);
                        if (tail.Length > 0) sb.AppendLine($"---- {f} ----").Append(tail);
                    }
                }
            }
        }
        catch { }
        var text = sb.ToString().Trim();
        return text.Length == 0 ? "（没有找到日志文件）" : text;
    }

    /// <summary>有界尾读：只读文件尾部窗口（256KB），数百 MB 的日志也不会全量载入内存。</summary>
    private static string ReadTailLines(string path, int lines)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return "";
            const long windowBytes = 256 * 1024;
            var seekPos = Math.Max(0, fs.Length - windowBytes);
            var partialFirstLine = false;
            if (seekPos > 0)
            {
                fs.Seek(seekPos - 1, SeekOrigin.Begin);
                partialFirstLine = fs.ReadByte() != '\n';
                fs.Seek(seekPos, SeekOrigin.Begin);
            }
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var firstPartial = partialFirstLine ? reader.ReadLine() : null;
            var all = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null) all.Add(line);
            // 窗口首行是被截断的旧行：行数还不够时把它（尾部截断）补在最前；
            // 若整个窗口只有这一行（如单个超长行日志），返回其尾部而不是空字符串。
            if (firstPartial is not null && all.Count < lines)
            {
                var clipped = firstPartial.Length > 8192 ? firstPartial[^8192..] : firstPartial;
                if (clipped.Length > 0) all.Insert(0, clipped);
            }
            return string.Join(Environment.NewLine, all.TakeLast(lines));
        }
        catch { return ""; }
    }
}
