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

    private readonly record struct PidInfo(int? Pid, int? Port);

    private PidInfo ReadPidInfo(ComponentDescriptor d)
    {
        try
        {
            var f = PidFile(d);
            if (!File.Exists(f)) return new PidInfo(null, null);
            var tokens = File.ReadAllText(f)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            int? pid = tokens.Length > 0 && int.TryParse(tokens[0], out var p) ? p : null;
            int? port = tokens.Length > 1 && int.TryParse(tokens[1], out var pt) ? pt : null;
            return new PidInfo(pid, port);
        }
        catch { return new PidInfo(null, null); }
    }

    private int? SavedPid(ComponentDescriptor d) => ReadPidInfo(d).Pid;

    private void WritePidInfo(ComponentDescriptor d, int pid, int? port)
    {
        try
        {
            Directory.CreateDirectory(_root.RunDir);
            var text = port is null ? $"{pid}\n" : $"{pid}\n{port.Value}\n";
            File.WriteAllText(PidFile(d), text, Encoding.ASCII);
        }
        catch { /* PID 文件仅用于端口改写后的归属跟踪与停止兜底 */ }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    /// <summary>纯函数：判断监听进程是否属于本根目录安装的该组件（可单测）。</summary>
    public static bool IsOurProcess(ComponentDescriptor descriptor, RootContext root,
        string? exePath, string? processName, bool pidFileMatches)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var dirs = new[] { descriptor.DirName }.Concat(descriptor.ExtraOwnerDirs);
            var normalizedExe = RootContext.Normalize(exePath);
            foreach (var dir in dirs)
            {
                var prefix = RootContext.Normalize(Path.Combine(root.RootPath, dir)) + "\\";
                if (normalizedExe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        // 拿不到模块路径时，仅当 PID 文件与进程名都对得上才认定为我们的。
        return pidFileMatches && processName is not null &&
               descriptor.ProcessNames.Contains(processName, StringComparer.OrdinalIgnoreCase);
    }

    private static (string? ExePath, string? Name, long? MemoryMB) InspectProcess(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            return (path, p.ProcessName, p.WorkingSet64 / (1024 * 1024));
        }
        catch { return (null, null, null); }
    }

    private List<int> FindOwnedProcesses(ComponentDescriptor d)
    {
        var result = new List<int>();
        foreach (var name in d.ProcessNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!IsOurProcess(d, _root, path, p.ProcessName, false)) continue;
                    result.Add(p.Id);
                }
                catch { /* 进程已退出或无权限读取模块路径 */ }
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
        long total = 0;
        var any = false;
        foreach (var name in d.ProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!IsOurProcess(d, _root, path, p.ProcessName, false)) continue;
                    total += p.WorkingSet64 / (1024 * 1024);
                    any = true;
                }
                catch { /* 进程已退出或无权限读取模块路径 */ }
                finally { p.Dispose(); }
            }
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

        if (info.Pid is int saved && IsProcessAlive(saved))
        {
            var (exe, name, memory) = InspectProcess(saved);
            if ((exe is not null || name is not null) &&
                IsOurProcess(d, _root, exe, name, pidFileMatches: true))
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
            if (IsOurProcess(d, _root, exe, name, pidFileMatches: info.Pid == ownerPid))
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
                var foundPid = found[0];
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
            var (install, version) = _installInfo(d);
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
                else if (_config.ErrorsForComponent(d).Any())
                    message = "配置错误（请查看诊断）";
                else
                    message = "已停止";
            }

            snapshots.Add(new ComponentSnapshot(d.Id, d.Name, install, runtime, version, displayPort,
                pid, procName, mem, message, IsBusy: false));
        }

        SnapshotsChanged?.Invoke(snapshots.ToArray());
        return snapshots;
    }

    public ComponentSnapshot SnapshotOf(string id) =>
        Refresh().First(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));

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
                    using var resp = await Http.GetAsync(
                        $"http://127.0.0.1:{port}/_cluster/health?wait_for_status=yellow&timeout=5s", ct);
                    if (!resp.IsSuccessStatusCode) return false;
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;
                    return status is "yellow" or "green";
                }
                default:
                    return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    // ------------------------------------------------------------ 启动

    /// <summary>从 env-conf 读取当前运行时的 RabbitMQ 节点名。</summary>
    private string RabbitNodeName()
    {
        try
        {
            var env = Path.Combine(_root.RootPath, "rabbitmq", "rabbitmq-env-conf.bat");
            if (File.Exists(env))
            {
                foreach (var line in File.ReadAllLines(env))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(line,
                        @"^\s*set\s+RABBITMQ_NODENAME=(\S+)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (m.Success) return m.Groups[1].Value.Trim();
                }
            }
        }
        catch { }
        return "rabbit@localhost";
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
        if (!Directory.Exists(erlangHome)) return;
        var epmd = Directory.EnumerateFiles(erlangHome, "epmd.exe", SearchOption.AllDirectories).FirstOrDefault();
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

    private string CookieValue()
    {
        var dir = Path.Combine(_root.AppDir, "erlang-cookie");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, ".erlang.cookie");
        if (File.Exists(file))
        {
            var existing = File.ReadAllText(file).Trim();
            if (existing.Length > 0) return existing;
        }
        var cookie = "DBDEV-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(file, cookie, Encoding.ASCII);
        return cookie;
    }

    public string ErlangCookieFile => Path.Combine(_root.AppDir, "erlang-cookie", ".erlang.cookie");

    private string WriteRabbitLaunchCmd()
    {
        var logDir = Path.Combine(_root.LogsDir, "rabbitmq");
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "rabbitmq-launch.cmd");
        File.WriteAllText(launcher,
            LaunchScripts.Build(Descriptors.ById("rabbitmq")!, _root, CookieValue()), Encoding.ASCII);
        return launcher;
    }

    private string WriteEsLaunchCmd()
    {
        var logDir = Path.Combine(_root.LogsDir, "elasticsearch");
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "es-launch.cmd");
        File.WriteAllText(launcher,
            LaunchScripts.Build(Descriptors.ById("es")!, _root), Encoding.ASCII);
        return launcher;
    }

    private string WriteMysqlLaunchCmd()
    {
        var logDir = _root.LogsDir;
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "mysql-launch.cmd");
        File.WriteAllText(launcher,
            LaunchScripts.Build(Descriptors.ById("mysql")!, _root), Encoding.ASCII);
        return launcher;
    }

    private string WriteRedisLaunchCmd()
    {
        var logDir = _root.LogsDir;
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "redis-launch.cmd");
        File.WriteAllText(launcher,
            LaunchScripts.Build(Descriptors.ById("redis")!, _root), Encoding.ASCII);
        return launcher;
    }

    private int Launch(ComponentDescriptor d)
    {
        switch (d.StartKind)
        {
            case StartKind.DirectExe when d.Id == "mysql":
            {
                var launcher = WriteMysqlLaunchCmd();
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
            }
            case StartKind.DirectExe when d.Id == "redis":
            {
                // MSYS2 构建只认相对配置路径，工作目录必须是 redis\。
                var launcher = WriteRedisLaunchCmd();
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
            }
            case StartKind.RabbitLaunchCmd:
            {
                var launcher = WriteRabbitLaunchCmd();
                // 不要把 CWD 设在 rabbitmq\：RabbitMQ 启动的 epmd 会常驻并继承这个 CWD，
                // 导致以后无法删除/替换 rabbitmq 程序目录。启动器内部用 %~dp0 相对路径。
                return Proc.StartDetached(ComSpec(), ["/c", launcher], _root.RootPath);
            }
            case StartKind.ElasticSearchLaunchCmd:
            {
                // ES 的 GC 日志相对 ES_HOME 写 logs/gc.log，启动前确保目录存在。
                Directory.CreateDirectory(Path.Combine(d.DirPath(_root), "logs"));
                var launcher = WriteEsLaunchCmd();
                return Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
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

    /// <summary>启动取消/超时清理：杀掉启动器进程树及本根目录下该组件的残留进程，并清理 PID 文件。</summary>
    private async Task AbortStartAsync(ComponentDescriptor d, int? launchedPid)
    {
        var pids = new HashSet<int>();
        if (launchedPid is int lp) pids.Add(lp);
        foreach (var owned in FindOwnedProcesses(d)) pids.Add(owned);
        var configuredPort = _config.GetPort(d.Id);
        if (configuredPort is int port)
        {
            var listeners = TcpTable.GetListeners();
            if (listeners.TryGetValue(port, out var owner))
            {
                var (exe, name, _) = InspectProcess(owner);
                if (IsOurProcess(d, _root, exe, name, SavedPid(d) == owner)) pids.Add(owner);
            }
        }

        foreach (var pid in pids)
            await ForceKillTreeAsync(pid);

        // 再扫一次残留的组件进程（例如启动器先退出、子进程仍在）。
        foreach (var owned in FindOwnedProcesses(d))
            await ForceKillTreeAsync(owned);

        try { File.Delete(PidFile(d)); } catch { }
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
            if (!CrossProcessGate.TryEnterComponent(id))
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
            if (gateAcquired) CrossProcessGate.ExitComponent(id);
            throw;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int? launchedPid = null;
        try
        {
            if (_isReadOnly()) throw new SupervisorException("当前为只读模式（路径待修复或状态文件版本过高），不能启动组件");
            var snap = SnapshotOf(id);
            if (snap.Runtime == RuntimeState.PortConflict)
                throw new SupervisorException($"{d.Name} 端口 {snap.Port} 被 {snap.ProcessName} (PID {snap.Pid}) 占用");
            if (snap.Runtime == RuntimeState.Running) return;
            if (!File.Exists(d.ExePath(_root)))
                throw new SupervisorException($"{d.Name} 未安装");

            var configErrors = _config.ErrorsForComponent(d).Select(kv => kv.Value).ToList();
            if (configErrors.Count > 0)
                throw new SupervisorException($"{d.Name} 配置有误，无法启动：{string.Join("；", configErrors)}");
            if (_config.GetPort(id) is null)
                throw new SupervisorException($"{d.Name} 端口配置缺失或无效，无法启动");
            if (d.HealthKind == HealthKind.RabbitApi && _config.GetSecondaryPort(id) is null)
                throw new SupervisorException($"{d.Name} 管理台端口配置缺失或无效，无法启动");

            await EnsureRabbitNodeAvailableAsync(d, cts.Token);

            cts.Token.ThrowIfCancellationRequested();
            SetOp(id, RuntimeState.Starting, cts);
            progress?.Report(new OperationProgress(id, "starting", $"正在启动 {d.Name}..."));
            _log.Info($"启动 {d.Name}");
            launchedPid = Launch(d);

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
                    if (owner is not null) WritePidInfo(d, owner.Value, port);
                    progress?.Report(new OperationProgress(id, "running", $"{d.Name} 已启动", 100));
                    _log.Info($"{d.Name} 启动成功");
                    return;
                }
                await Task.Delay(1000, cts.Token);
            }

            var tail = LogTail(d);
            _log.Warn($"{d.Name} 启动超时。{tail}");
            await AbortStartAsync(d, launchedPid);
            throw new SupervisorException($"{d.Name} 启动超时（{d.StartupTimeoutSec} 秒未就绪）。日志：{d.MainLogPath(_root)}\r\n{tail}");
        }
        catch (OperationCanceledException)
        {
            if (launchedPid is not null)
            {
                try { await AbortStartAsync(d, launchedPid); } catch { }
            }
            _log.Info($"{d.Name} 启动已取消");
            throw new OperationCanceledException($"{d.Name} 启动已取消", cts.Token);
        }
        finally
        {
            ClearOp(id);
            sem.Release();
            if (gateAcquired) CrossProcessGate.ExitComponent(id);
            Refresh();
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
            if (!CrossProcessGate.TryEnterComponent(id))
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
            if (gateAcquired) CrossProcessGate.ExitComponent(id);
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
            if (gateAcquired) CrossProcessGate.ExitComponent(id);
            Refresh();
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
                if (!IsOurProcess(d, _root, exe, name, SavedPid(d) == extPid))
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
                    await Proc.RunAsync(Proc.Hidden(exe,
                        ["--protocol=tcp", "-h", "127.0.0.1", "-P", mysqlPort.ToString(), "-u", d.AccountUser, $"-p{d.AccountPassword}", "shutdown"]), 30000, ct);
                    break;
                }
                case StopKind.RedisCli when port is int redisPort:
                {
                    gracefulIssued = true;
                    var exe = Path.Combine(d.DirPath(_root), "redis-cli.exe");
                    await Proc.RunAsync(Proc.Hidden(exe,
                        ["-h", "127.0.0.1", "-p", redisPort.ToString(), "shutdown"]), 30000, ct);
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
                    await Proc.RunAsync(psi, 60000, ct);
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
        catch (Exception ex) { _log.Warn($"停止 {d.Name} 命令异常：{ex.Message}"); }

        ct.ThrowIfCancellationRequested();
        if (!gracefulIssued)
        {
            await ForceKillTreeAsync(ownerPid);
        }
        else
        {
            var deadline = DateTime.UtcNow.AddSeconds(25);
            while (DateTime.UtcNow < deadline && port is int p && TcpTable.PortOwner(p) is not null)
                await Task.Delay(500, ct);

            // 端口释放不等于进程退出：MySQL 关闭时要等文件句柄真正释放，否则紧接着的重启会报 ibdata1 must be writable。
            await WaitProcessExitAsync(ownerPid, TimeSpan.FromSeconds(20), ct);

            if (IsProcessAlive(ownerPid))
            {
                var (p2, n2, _) = InspectProcess(ownerPid);
                if (IsOurProcess(d, _root, p2, n2, SavedPid(d) == ownerPid))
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
            if (IsOurProcess(d, _root, p5, n5, pidFileMatches: true))
                throw new SupervisorException($"{d.Name} 停止失败，进程 PID {ownerPid} 仍在运行");
        }

        if (port is int p6 && TcpTable.PortOwner(p6) is int stillOwner)
        {
            var (p7, n7, _) = InspectProcess(stillOwner);
            if (IsOurProcess(d, _root, p7, n7, SavedPid(d) == stillOwner))
                throw new SupervisorException($"{d.Name} 停止失败，端口 {p6} 仍被占用");
        }

        try { File.Delete(PidFile(d)); } catch { }
        if (!quiet) _log.Info($"{d.Name} 已停止");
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
        await StopAsync(id, progress, ct);
        await StartAsync(id, progress, ct);
    }

    // ------------------------------------------------------------ 全部启停

    public async Task<IReadOnlyList<(string Id, bool Ok, string Message)>> StartAllAsync(
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default,
        IReadOnlyCollection<string>? skipIds = null)
    {
        var results = new List<(string, bool, string)>();
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var id in Descriptors.StartOrder)
            {
                ct.ThrowIfCancellationRequested();
                if (skipIds is not null && skipIds.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                var d = Descriptors.ById(id)!;
                if (!File.Exists(d.ExePath(_root)))
                {
                    results.Add((id, false, "未安装"));
                    continue;
                }
                try
                {
                    await StartAsync(id, progress, ct);
                    results.Add((id, true, "已启动"));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    results.Add((id, false, ex.Message));
                    _log.Warn($"全部启动中 {d.Name} 失败：{ex.Message}");
                }
            }
            return results;
        }
        finally
        {
            Refresh();
        }
    }

    public async Task<IReadOnlyList<(string Id, bool Ok, string Message)>> StopAllAsync(
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var results = new List<(string, bool, string)>();
        try
        {
            ct.ThrowIfCancellationRequested();
            foreach (var id in Descriptors.StopOrder)
            {
                ct.ThrowIfCancellationRequested();
                var d = Descriptors.ById(id)!;
                try
                {
                    await StopAsync(id, progress, ct);
                    results.Add((id, true, "已停止"));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    results.Add((id, false, ex.Message));
                    _log.Warn($"全部停止中 {d.Name} 失败：{ex.Message}");
                }
            }
            return results;
        }
        finally
        {
            Refresh();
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

    private static string ReadTailLines(string path, int lines)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var all = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null) all.Add(line);
            return string.Join(Environment.NewLine, all.TakeLast(lines));
        }
        catch { return ""; }
    }
}
