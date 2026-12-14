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

    private readonly Dictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Semaphore> _processGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _opsGate = new();
    private readonly Dictionary<string, (RuntimeState State, CancellationTokenSource Cts)> _ops =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public Supervisor(RootContext root, ConfigStore config, DevLog log,
        Func<bool> isReadOnly,
        Func<ComponentDescriptor, (InstallState, string?)> installInfo)
    {
        _root = root;
        _config = config;
        _log = log;
        _isReadOnly = isReadOnly;
        _installInfo = installInfo;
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

    /// <summary>跨进程操作锁：UI 与多个 CLI 进程同时操作同一组件时只允许一个。</summary>
    private Semaphore GateFor(string id)
    {
        lock (_opsGate)
        {
            if (!_processGates.TryGetValue(id, out var gate))
            {
                gate = new Semaphore(1, 1, $@"Local\MiddlewareConsole.Op.{id}");
                _processGates[id] = gate;
            }
            return gate;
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

    private int? SavedPid(ComponentDescriptor d)
    {
        try
        {
            var f = PidFile(d);
            if (File.Exists(f) && int.TryParse(File.ReadAllText(f).Trim(), out var pid)) return pid;
        }
        catch { }
        return null;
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

    /// <summary>轻量刷新全部快照（端口表 + 进程信息 + 配置端口）。</summary>
    public IReadOnlyList<ComponentSnapshot> Refresh()
    {
        try { _config.Reload(); } catch { /* 保持上次解析结果 */ }
        var listeners = TcpTable.GetListeners();
        var snapshots = new List<ComponentSnapshot>();

        foreach (var d in Descriptors.Services)
        {
            var (install, version) = _installInfo(d);
            var port = _config.GetPort(d.Id);
            RuntimeState runtime;
            string message;
            int? pid = null;
            string? procName = null;
            long? mem = null;

            lock (_opsGate)
            {
                _ops.TryGetValue(d.Id, out var op);
                if (op.Cts is not null)
                {
                    runtime = op.State;
                    message = op.State == RuntimeState.Starting ? "启动中..." : "停止中...";
                    snapshots.Add(new ComponentSnapshot(d.Id, d.Name, install, runtime, version, port,
                        null, null, null, message, IsBusy: true));
                    continue;
                }
            }

            if (port is not null && listeners.TryGetValue(port.Value, out var ownerPid))
            {
                pid = ownerPid;
                var (exePath, name, memory) = InspectProcess(ownerPid);
                procName = name;
                mem = memory;
                var ours = IsOurProcess(d, _root, exePath, name, SavedPid(d) == ownerPid);
                if (ours)
                {
                    runtime = RuntimeState.Running;
                    mem = ComponentMemoryMB(d) ?? mem;
                    message = mem is null ? "运行中" : $"运行中 · {mem} MB";
                }
                else
                {
                    runtime = RuntimeState.PortConflict;
                    message = $"端口冲突（{name ?? "未知进程"}，PID {ownerPid}）";
                }
            }
            else
            {
                runtime = RuntimeState.Stopped;
                message = install == InstallState.NotInstalled ? "未安装" : "已停止";
            }

            snapshots.Add(new ComponentSnapshot(d.Id, d.Name, install, runtime, version, port,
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
                    var port = _config.GetPort(d.Id) ?? 3306;
                    var (code, _) = await Proc.RunAsync(Proc.Hidden(exe,
                        ["--protocol=tcp", "-h", "127.0.0.1", "-P", port.ToString(), "-u", d.AccountUser, $"-p{d.AccountPassword}", "ping"]), 10000, ct);
                    return code == 0;
                }
                case HealthKind.RedisPing:
                {
                    var exe = Path.Combine(d.DirPath(_root), "redis-cli.exe");
                    var port = _config.GetPort(d.Id) ?? 6379;
                    var (code, output) = await Proc.RunAsync(Proc.Hidden(exe,
                        ["-h", "127.0.0.1", "-p", port.ToString(), "ping"]), 10000, ct);
                    return code == 0 && output.Contains("PONG", StringComparison.OrdinalIgnoreCase);
                }
                case HealthKind.RabbitApi:
                {
                    var mgmtPort = _config.GetSecondaryPort(d.Id) ?? 15672;
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{mgmtPort}/api/overview");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{d.AccountUser}:{d.AccountPassword}")));
                    using var resp = await Http.SendAsync(req, ct);
                    return resp.IsSuccessStatusCode;
                }
                case HealthKind.ElasticHealth:
                {
                    var port = _config.GetPort(d.Id) ?? 9200;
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
        var cookie = CookieValue();
        var lines = new[]
        {
            "@echo off",
            $"set RABBITMQ_BASE={Path.Combine(_root.DataDir, "rabbitmq")}",
            $"set RABBITMQ_CONF_ENV_FILE={Path.Combine(_root.RootPath, "rabbitmq", "rabbitmq-env-conf.bat")}",
            $"set ERLANG_HOME={Path.Combine(_root.RootPath, "erlang")}",
            $"set RABBITMQ_ERLANG_COOKIE={cookie}",
            $"\"{Path.Combine(_root.RootPath, "rabbitmq", "sbin", "rabbitmq-server.bat")}\" >> \"{Path.Combine(logDir, "console.out.log")}\" 2>> \"{Path.Combine(logDir, "console.err.log")}\"",
        };
        File.WriteAllLines(launcher, lines, Encoding.ASCII);
        return launcher;
    }

    private string WriteEsLaunchCmd()
    {
        var logDir = Path.Combine(_root.LogsDir, "elasticsearch");
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "es-launch.cmd");
        var lines = new[]
        {
            "@echo off",
            $"\"{Path.Combine(_root.RootPath, "elasticsearch", "bin", "elasticsearch.bat")}\" >> \"{Path.Combine(logDir, "console.out.log")}\" 2>> \"{Path.Combine(logDir, "console.err.log")}\"",
        };
        File.WriteAllLines(launcher, lines, Encoding.ASCII);
        return launcher;
    }

    private string WriteMysqlLaunchCmd()
    {
        var logDir = _root.LogsDir;
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "mysql-launch.cmd");
        var lines = new[]
        {
            "@echo off",
            $"\"{Path.Combine(_root.RootPath, "mysql", "bin", "mysqld.exe")}\" --defaults-file=\"{Path.Combine(_root.RootPath, "mysql", "my.ini")}\" >> \"{Path.Combine(logDir, "mysql-console.out.log")}\" 2>> \"{Path.Combine(logDir, "mysql-console.err.log")}\"",
        };
        File.WriteAllLines(launcher, lines, Encoding.ASCII);
        return launcher;
    }

    private string WriteRedisLaunchCmd()
    {
        var logDir = _root.LogsDir;
        Directory.CreateDirectory(logDir);
        var launcher = Path.Combine(_root.RunDir, "redis-launch.cmd");
        var lines = new[]
        {
            "@echo off",
            $"\"{Path.Combine(_root.RootPath, "redis", "redis-server.exe")}\" db.conf >> \"{Path.Combine(logDir, "redis-console.out.log")}\" 2>> \"{Path.Combine(logDir, "redis-console.err.log")}\"",
        };
        File.WriteAllLines(launcher, lines, Encoding.ASCII);
        return launcher;
    }

    private void Launch(ComponentDescriptor d)
    {
        switch (d.StartKind)
        {
            case StartKind.DirectExe when d.Id == "mysql":
            {
                var launcher = WriteMysqlLaunchCmd();
                Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
                break;
            }
            case StartKind.DirectExe when d.Id == "redis":
            {
                // MSYS2 构建只认相对配置路径，工作目录必须是 redis\。
                var launcher = WriteRedisLaunchCmd();
                Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
                break;
            }
            case StartKind.RabbitLaunchCmd:
            {
                var launcher = WriteRabbitLaunchCmd();
                // 不要把 CWD 设在 rabbitmq\：RabbitMQ 启动的 epmd 会常驻并继承这个 CWD，
                // 导致以后无法删除/替换 rabbitmq 程序目录。启动器内部全是绝对路径。
                Proc.StartDetached(ComSpec(), ["/c", launcher], _root.RootPath);
                break;
            }
            case StartKind.ElasticSearchLaunchCmd:
            {
                // ES 的 GC 日志相对 ES_HOME 写 logs/gc.log，启动前确保目录存在。
                Directory.CreateDirectory(Path.Combine(d.DirPath(_root), "logs"));
                var launcher = WriteEsLaunchCmd();
                Proc.StartDetached(ComSpec(), ["/c", launcher], d.DirPath(_root));
                break;
            }
            default:
                Proc.StartDetached(d.ExePath(_root), [], d.DirPath(_root));
                break;
        }
    }

    private static string ComSpec() =>
        Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public async Task StartAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        var gate = GateFor(id);
        if (!gate.WaitOne(0)) throw new SupervisorException($"{d.Name} 正在由另一个进程操作，请稍候");
        var sem = LockFor(id);
        try
        {
            if (!await sem.WaitAsync(0, ct)) throw new SupervisorException($"{d.Name} 正在操作中，请稍候");
        }
        catch
        {
            gate.Release();
            throw;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (_isReadOnly()) throw new SupervisorException("当前为只读模式（路径待修复），不能启动组件");
            var snap = SnapshotOf(id);
            if (snap.Runtime == RuntimeState.PortConflict)
                throw new SupervisorException($"{d.Name} 端口 {snap.Port} 被 {snap.ProcessName} (PID {snap.Pid}) 占用");
            if (snap.Runtime == RuntimeState.Running) return;
            if (!File.Exists(d.ExePath(_root)))
                throw new SupervisorException($"{d.Name} 未安装");

            await EnsureRabbitNodeAvailableAsync(d, cts.Token);

            SetOp(id, RuntimeState.Starting, cts);
            progress?.Report(new OperationProgress(id, "starting", $"正在启动 {d.Name}..."));
            _log.Info($"启动 {d.Name}");
            Launch(d);

            var deadline = DateTime.UtcNow.AddSeconds(d.StartupTimeoutSec);
            while (DateTime.UtcNow < deadline)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (await CheckHealthAsync(d, cts.Token))
                {
                    var owner = _config.GetPort(id) is { } p ? TcpTable.PortOwner(p) : null;
                    if (owner is not null)
                    {
                        try { File.WriteAllText(PidFile(d), owner.ToString(), Encoding.ASCII); } catch { }
                    }
                    progress?.Report(new OperationProgress(id, "running", $"{d.Name} 已启动", 100));
                    _log.Info($"{d.Name} 启动成功");
                    return;
                }
                await Task.Delay(1000, cts.Token);
            }

            var tail = LogTail(d);
            _log.Warn($"{d.Name} 启动超时。{tail}");
            try { await StopInternalAsync(d, quiet: true, CancellationToken.None); } catch { }
            throw new SupervisorException($"{d.Name} 启动超时（{d.StartupTimeoutSec} 秒未就绪）。日志：{d.MainLogPath(_root)}\r\n{tail}");
        }
        catch (OperationCanceledException)
        {
            throw new SupervisorException($"{d.Name} 启动已取消");
        }
        finally
        {
            ClearOp(id);
            sem.Release();
            gate.Release();
            Refresh();
        }
    }

    // ------------------------------------------------------------ 停止

    public async Task StopAsync(string id, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var d = Descriptors.ById(id) ?? throw new ArgumentException($"未知组件 {id}");
        var gate = GateFor(id);
        if (!gate.WaitOne(0)) throw new SupervisorException($"{d.Name} 正在由另一个进程操作，请稍候");
        var sem = LockFor(id);
        try
        {
            if (!await sem.WaitAsync(0, ct)) throw new SupervisorException($"{d.Name} 正在操作中，请稍候");
        }
        catch
        {
            gate.Release();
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
        finally
        {
            ClearOp(id);
            sem.Release();
            gate.Release();
            Refresh();
        }
    }

    private async Task StopInternalAsync(ComponentDescriptor d, bool quiet, CancellationToken ct)
    {
        var port = _config.GetPort(d.Id);
        var ownerPid = port is null ? null : TcpTable.PortOwner(port.Value);
        if (ownerPid is null)
        {
            try { File.Delete(PidFile(d)); } catch { }
            return;
        }
        var (exePath, name, _) = InspectProcess(ownerPid.Value);
        var ours = IsOurProcess(d, _root, exePath, name, SavedPid(d) == ownerPid.Value);
        if (!ours) throw new SupervisorException($"{d.Name} 端口 {port} 被外部进程占用，拒绝停止");

        if (!quiet) _log.Info($"停止 {d.Name}");
        try
        {
            switch (d.StopKind)
            {
                case StopKind.MysqlAdmin:
                {
                    var exe = Path.Combine(d.DirPath(_root), "bin", "mysqladmin.exe");
                    await Proc.RunAsync(Proc.Hidden(exe,
                        ["--protocol=tcp", "-h", "127.0.0.1", "-P", (port ?? 3306).ToString(), "-u", d.AccountUser, $"-p{d.AccountPassword}", "shutdown"]), 30000, ct);
                    break;
                }
                case StopKind.RedisCli:
                {
                    var exe = Path.Combine(d.DirPath(_root), "redis-cli.exe");
                    await Proc.RunAsync(Proc.Hidden(exe,
                        ["-h", "127.0.0.1", "-p", (port ?? 6379).ToString(), "shutdown"]), 30000, ct);
                    break;
                }
                case StopKind.RabbitCtl:
                {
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
                    await Proc.RunAsync(Proc.Hidden(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                        ["/PID", ownerPid.Value.ToString(), "/T"]), 30000, ct);
                    await Task.Delay(2000, ct);
                    if (port is not null && TcpTable.PortOwner(port.Value) is not null)
                    {
                        await Proc.RunAsync(Proc.Hidden(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                            ["/PID", ownerPid.Value.ToString(), "/T", "/F"]), 30000, ct);
                    }
                    break;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Warn($"停止 {d.Name} 命令异常：{ex.Message}"); }

        var deadline = DateTime.UtcNow.AddSeconds(25);
        while (DateTime.UtcNow < deadline && port is not null && TcpTable.PortOwner(port.Value) is not null)
            await Task.Delay(500, ct);

        // 端口释放不等于进程退出：MySQL 关闭时要等文件句柄真正释放，否则紧接着的重启会报 ibdata1 must be writable。
        await WaitProcessExitAsync(ownerPid.Value, TimeSpan.FromSeconds(20), ct);

        if (port is not null && TcpTable.PortOwner(port.Value) is { } still && still == ownerPid.Value)
        {
            var (p2, n2, _) = InspectProcess(still);
            if (IsOurProcess(d, _root, p2, n2, SavedPid(d) == still))
            {
                await Proc.RunAsync(Proc.Hidden(Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                    ["/PID", still.ToString(), "/T", "/F"]), 30000, CancellationToken.None);
                await Task.Delay(2000, CancellationToken.None);
            }
        }

        if (port is not null && TcpTable.PortOwner(port.Value) is not null)
        {
            var (p3, n3, _) = InspectProcess(TcpTable.PortOwner(port.Value)!.Value);
            if (IsOurProcess(d, _root, p3, n3, false))
                throw new SupervisorException($"{d.Name} 停止失败，端口 {port} 仍被占用");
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
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var results = new List<(string, bool, string)>();
        foreach (var id in Descriptors.StartOrder)
        {
            var d = Descriptors.ById(id)!;
            if (!File.Exists(d.ExePath(_root)))
            {
                results.Add((id, false, "未安装"));
                continue;
            }
            try { await StartAsync(id, progress, ct); results.Add((id, true, "已启动")); }
            catch (Exception ex) { results.Add((id, false, ex.Message)); _log.Warn($"全部启动中 {d.Name} 失败：{ex.Message}"); }
        }
        Refresh();
        return results;
    }

    public async Task<IReadOnlyList<(string Id, bool Ok, string Message)>> StopAllAsync(
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var results = new List<(string, bool, string)>();
        foreach (var id in Descriptors.StopOrder)
        {
            try { await StopAsync(id, progress, ct); results.Add((id, true, "已停止")); }
            catch (Exception ex) { results.Add((id, false, ex.Message)); _log.Warn($"全部停止中 {id} 失败：{ex.Message}"); }
        }
        Refresh();
        return results;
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
