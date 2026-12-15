using MiddlewareConsole.Core;

namespace MiddlewareConsole.Cli;

/// <summary>命令行入口：与旧 db.bat 的动作/别名/退出码对齐（成功 0，失败 1）。</summary>
public static class CliRunner
{
    private sealed class ActionProgress(Action<OperationProgress> handler) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => handler(value);
    }

    public static string Usage => """
        用法:
          MiddlewareConsole.exe                       打开控制面板
          MiddlewareConsole.exe status                查看状态、版本、账号和连接地址
          MiddlewareConsole.exe start <target>        启动组件（mysql|redis|rabbitmq|es|nacos|all，别名 rabbit/mq/elasticsearch）
          MiddlewareConsole.exe stop <target>         停止组件
          MiddlewareConsole.exe restart <target>      重启组件
          MiddlewareConsole.exe install <id>          安装组件（可选 --file <本地zip路径>）
          MiddlewareConsole.exe repair <id>           修复/重装组件（保留数据与配置）
          MiddlewareConsole.exe remove <id> [--with-data] [--with-logs]
          MiddlewareConsole.exe repair-paths          修复搬家后的路径配置
        """;

    public static async Task<int> RunAsync(AppEngine engine, string[] args, CancellationToken ct = default)
    {
        var progress = new ActionProgress(p =>
        {
            if (p.Percent >= 0)
                Console.WriteLine($"  [{p.Stage}] {p.Message} ({p.Percent:0}%)");
            else
                Console.WriteLine($"  [{p.Stage}] {p.Message}");
        });

        if (args.Length == 0) { Console.WriteLine(Usage); return 1; }
        var action = args[0].Trim().ToLowerInvariant();

        // 路径待修复：只阻止“会写入/启动”的命令；stop 必须始终可用，否则无法先停组件再修复。
        engine.RefreshPathPlan();
        var pathBroken = engine.PathPlan.Count > 0 || engine.RootMoved;
        var blockedByPath = action is "start" or "restart" or "install" or "repair" or "remove";
        if (pathBroken && blockedByPath)
        {
            Console.WriteLine($"检测到根目录已移动（{engine.Root.RootPath}），有 {engine.PathPlan.Count} 项路径配置待修复。");
            foreach (var e in engine.PathPlan)
                Console.WriteLine($"  {e.FileRel} 第 {e.LineIndex + 1} 行 {e.ConfigKey}: {e.OldValue} -> {e.NewValue}");
            Console.WriteLine("请先执行：MiddlewareConsole.exe repair-paths（如组件仍在运行，先执行 stop all）");
            return 1;
        }
        if (engine.State.SchemaTooNew &&
            action is ("start" or "restart" or "install" or "repair" or "remove" or "repair-paths"))
        {
            Console.WriteLine($"state.json schema={engine.State.Schema} 高于当前支持的 {AppState.CurrentSchema}，已进入只读模式，拒绝修改：{action}");
            Console.WriteLine("请使用更高版本程序处理该状态文件；status / stop 仍可使用");
            return 1;
        }

        try
        {
            switch (action)
            {
                case "help":
                case "-h":
                case "--help":
                    Console.WriteLine(Usage);
                    return 0;
                case "status":
                    PrintStatus(engine);
                    return 0;
                case "start":
                case "stop":
                case "restart":
                {
                    var target = Descriptors.ResolveTarget(args.ElementAtOrDefault(1));
                    if (target is null) { Console.WriteLine(Usage); return 1; }
                    if (target == "erlang")
                    {
                        Console.WriteLine("[FAIL] Erlang 是 RabbitMQ 的运行时依赖，不能单独启停；请对 rabbitmq（rmq/rabbit/mq）操作");
                        return 1;
                    }
                    return await RunLifecycleAsync(engine, action, target, progress, ct);
                }
                case "install":
                {
                    if (!ValidateOptions(args, ["--file"])) { Console.WriteLine(Usage); return 1; }
                    var id = NormalizeCatalogId(args.ElementAtOrDefault(1));
                    var entry = id is null ? null : engine.Catalog.Find(id);
                    if (id is null || entry is null) { Console.WriteLine($"清单中没有组件 {args.ElementAtOrDefault(1)}"); Console.WriteLine(Usage); return 1; }
                    if (!TryGetFileOption(args, out var local)) { Console.WriteLine("错误：--file 后必须跟本地 zip 路径（或直接不写 --file 走在线安装）"); Console.WriteLine(Usage); return 1; }
                    var result = await InstallWithRegistrationAsync(engine, id, new InstallOptions(local), progress, ct);
                    Console.WriteLine($"[ OK ] {id} {result.Version} 安装完成（来源 {result.Source}）");
                    return 0;
                }
                case "repair":
                {
                    if (!ValidateOptions(args, ["--file"])) { Console.WriteLine(Usage); return 1; }
                    var id = NormalizeCatalogId(args.ElementAtOrDefault(1));
                    if (id is null || engine.Catalog.Find(id) is null) { Console.WriteLine(Usage); return 1; }
                    if (!TryGetFileOption(args, out var local)) { Console.WriteLine("错误：--file 后必须跟本地 zip 路径（或直接不写 --file 走在线修复）"); Console.WriteLine(Usage); return 1; }
                    var result = await InstallWithRegistrationAsync(engine, id, new InstallOptions(local, Repair: true), progress, ct);
                    Console.WriteLine($"[ OK ] {id} {result.Version} 修复完成");
                    return 0;
                }
                case "remove":
                {
                    if (!ValidateOptions(args, ["--with-data", "--with-logs"])) { Console.WriteLine(Usage); return 1; }
                    var id = NormalizeCatalogId(args.ElementAtOrDefault(1));
                    if (id is null || Descriptors.ById(id) is null) { Console.WriteLine(Usage); return 1; }
                    var withData = HasFlag(args, "--with-data");
                    var withLogs = HasFlag(args, "--with-logs");
                    await engine.Provisioner.RemoveAsync(id, withData, withLogs, ct);
                    engine.Unregister(id);
                    var kept = new List<string>();
                    if (!withData) kept.Add("data");
                    if (!withLogs) kept.Add("logs");
                    Console.WriteLine($"[ OK ] {id} 已移除" +
                                      (kept.Count > 0 ? $"（保留 {string.Join(" 与 ", kept)}）" : "（程序、数据与日志均已删除）"));
                    return 0;
                }
                case "repair-paths":
                {
                    engine.RefreshPathPlan();
                    if (engine.PathPlan.Count == 0 && !engine.RootMoved) { Console.WriteLine("没有待修复的路径配置"); return 0; }
                    if (engine.RootMoved)
                        Console.WriteLine($"  根路径快照: {engine.State.RootPath} -> {engine.Root.RootPath}");
                    engine.ApplyPathRepair();
                    Console.WriteLine("[ OK ] 路径配置已修复");
                    return 0;
                }
                default:
                    Console.WriteLine(Usage);
                    return 1;
            }
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[FAIL] 操作已取消");
            return 1;
        }
        catch (ProvisionException ex)
        {
            // 部分安装的登记只由 InstallWithRegistrationAsync 做一次（规范 id），此处不再重复登记。
            Console.WriteLine($"[FAIL] {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is SupervisorException or InvalidOperationException or ArgumentException)
        {
            Console.WriteLine($"[FAIL] {ex.Message}");
            return 1;
        }
    }

    /// <summary>与启停共用别名解析（rabbit/mq/elasticsearch 等）；all 不是可安装 id。</summary>
    private static string? NormalizeCatalogId(string? raw)
    {
        var target = Descriptors.ResolveTarget(raw);
        return target is null or "all" ? null : target;
    }

    /// <summary>拒绝本动词不识别的 --* 选项（--file= 型按前缀名匹配），防止拼写错误被静默忽略。</summary>
    private static bool ValidateOptions(string[] args, string[] allowed)
    {
        foreach (var arg in args.Skip(2))
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            var name = arg;
            var eq = arg.IndexOf('=');
            if (eq > 0) name = arg[..eq];
            if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine($"错误：未知选项 {arg}（本命令允许：{string.Join(" ", allowed)}）");
                return false;
            }
            // --with-data 这类布尔旗标不接受 =值 形式。
            if (eq > 0 && !name.Equals("--file", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"错误：选项 {name} 不接受 =值 形式");
                return false;
            }
        }
        return true;
    }

    /// <summary>--file 出现时必须带非空路径值；未出现返回 (true, null) 走在线安装。</summary>
    private static bool TryGetFileOption(string[] args, out string? local)
    {
        local = GetOptionValue(args, "--file");
        var present = args.Any(a => a.Equals("--file", StringComparison.OrdinalIgnoreCase) ||
                                    a.StartsWith("--file=", StringComparison.OrdinalIgnoreCase));
        if (!present) return true;
        return !string.IsNullOrWhiteSpace(local) && !local.StartsWith("--", StringComparison.Ordinal);
    }

    private static async Task<ProvisionResult> InstallWithRegistrationAsync(
        AppEngine engine, string id, InstallOptions options,
        IProgress<OperationProgress> progress, CancellationToken ct)
    {
        try
        {
            var result = await engine.Provisioner.InstallAsync(id, options, progress, ct);
            return engine.RegisterResult(id, result);
        }
        catch (ProvisionException ex) when (ex.Partial is not null)
        {
            engine.RegisterResult(id, ex.Partial);
            throw;
        }
    }

    private static async Task<int> RunLifecycleAsync(AppEngine engine, string action, string target,
        IProgress<OperationProgress> progress, CancellationToken ct)
    {
        if (target == "all")
        {
            var results = action switch
            {
                "start" => await engine.Supervisor.StartAllAsync(progress, ct),
                "stop" => await engine.Supervisor.StopAllAsync(progress, ct),
                _ => await RestartAllAsync(engine, progress, ct),
            };
            var ok = 0;
            foreach (var r in results)
            {
                Console.WriteLine(r.Ok ? $"[ OK ] {r.Id} {r.Message}" : $"[FAIL] {r.Id} {r.Message}");
                if (r.Ok) ok++;
            }
            Console.WriteLine($"完成 {ok}/{results.Count}");
            if (action == "start") PrintStatus(engine);
            return ok == results.Count ? 0 : 1;
        }

        var descriptor = Descriptors.ById(target);
        if (descriptor is null) { Console.WriteLine(Usage); return 1; }
        try
        {
            switch (action)
            {
                case "start": await engine.Supervisor.StartAsync(target, progress, ct); break;
                case "stop": await engine.Supervisor.StopAsync(target, progress, ct); break;
                case "restart": await engine.Supervisor.RestartAsync(target, progress, ct); break;
            }
            var snap = engine.Supervisor.SnapshotOf(target);
            Console.WriteLine($"[ OK ] {descriptor.Name} {snap.Message}（PID {snap.Pid?.ToString() ?? "-"}）");
            if (action is "start" or "restart") PrintStatus(engine);
            return 0;
        }
        catch (Exception ex) when (ex is SupervisorException or OperationCanceledException)
        {
            Console.WriteLine($"[FAIL] {descriptor.Name}：{ex.Message}");
            Console.WriteLine("---- 最近日志 ----");
            Console.WriteLine(engine.Supervisor.LogTail(descriptor));
            return 1;
        }
    }

    private static async Task<IReadOnlyList<(string Id, bool Ok, string Message)>> RestartAllAsync(
        AppEngine engine, IProgress<OperationProgress> progress, CancellationToken ct)
    {
        var stop = await engine.Supervisor.StopAllAsync(progress, ct);
        var stopFailures = stop
            .Where(r => !r.Ok)
            .ToDictionary(r => r.Id, r => r.Message, StringComparer.OrdinalIgnoreCase);
        var failedStopIds = stopFailures.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var start = await engine.Supervisor.StartAllAsync(progress, ct, failedStopIds);
        var startMap = start.ToDictionary(r => r.Id, r => r, StringComparer.OrdinalIgnoreCase);

        var merged = new List<(string, bool, string)>();
        foreach (var id in Descriptors.StartOrder)
        {
            if (stopFailures.TryGetValue(id, out var stopMessage))
                merged.Add((id, false, $"停止失败，未重启：{stopMessage}"));
            else if (startMap.TryGetValue(id, out var s))
                merged.Add(s);
            else
                merged.Add((id, false, "未启动"));
        }
        return merged;
    }

    public static void PrintStatus(AppEngine engine)
    {
        engine.RefreshPathPlan();
        var snapshots = engine.Supervisor.Refresh();
        Console.WriteLine();
        Console.WriteLine("============================================================");
        Console.WriteLine($"  中间件管理  {engine.Root.RootPath}");
        Console.WriteLine("============================================================");
        if (engine.CatalogError is not null)
            Console.WriteLine($"  [WARN] 组件清单加载失败（使用内置默认清单）：{engine.CatalogError}");
        if (engine.PathPlan.Count > 0 || engine.RootMoved)
            Console.WriteLine($"  [WARN] 根路径待修复：{engine.PathPlan.Count} 项配置（repair-paths）");
        if (engine.State.SchemaTooNew)
            Console.WriteLine($"  [WARN] state.json schema={engine.State.Schema} 高于支持的 {AppState.CurrentSchema}：只读保护，不会覆盖原文件");
        if (engine.Config.HasErrors)
        {
            Console.WriteLine($"  [WARN] 配置存在 {engine.Config.Errors.Count} 项错误：");
            foreach (var kv in engine.Config.Errors)
                Console.WriteLine($"    {kv.Key}: {kv.Value}");
        }

        long totalMem = 0;
        var running = 0;
        foreach (var snap in snapshots)
        {
            var d = Descriptors.ById(snap.Id)!;
            Console.WriteLine();
            var stateText = snap.Install == InstallState.NotInstalled ? "未安装" : snap.Runtime switch
            {
                RuntimeState.Running => "运行中",
                RuntimeState.PortConflict => "端口冲突",
                RuntimeState.Starting => "启动中",
                RuntimeState.Stopping => "停止中",
                RuntimeState.Failed => "启动失败",
                _ => "已停止",
            };
            var memText = snap.MemoryMB is null ? "-" : $"{snap.MemoryMB} MB";
            if (snap.Runtime == RuntimeState.Running && snap.MemoryMB is not null)
            {
                totalMem += snap.MemoryMB.Value;
                running++;
            }
            Console.WriteLine($"[{snap.Name}] {stateText}" +
                              (snap.Runtime == RuntimeState.PortConflict ? $"（{snap.ProcessName}，PID {snap.Pid}）" : ""));
            Console.WriteLine($"  版本: {snap.Version ?? "-"}    端口: {engine.PortsText(d)}    内存: {memText}" +
                              (snap.Pid is not null ? $"    PID: {snap.Pid}" : ""));
            Console.WriteLine($"  连接: {engine.ConnectionInfo(d).Replace("\r\n", "  ")}");
            Console.WriteLine($"  数据: {d.DataPath(engine.Root)}    日志: {d.MainLogPath(engine.Root)}");
            if (snap.Install == InstallState.NotInstalled)
                Console.WriteLine($"  安装: MiddlewareConsole.exe install {snap.Id}");
            else if (snap.Install == InstallState.NeedsRepair)
                Console.WriteLine("  注意: 已安装但未通过验证，请修复后使用");
            else if (snap.Install == InstallState.VersionUnknown)
                Console.WriteLine("  注意: 版本未知，可执行 repair 或手动确认");
        }
        Console.WriteLine();
        Console.WriteLine($"运行中: {running} 个    合计内存: {totalMem:N0} MB    预计空闲占用: {engine.EstimateIdleMB():N0} MB");
        Console.WriteLine($"全部启动/停止: MiddlewareConsole.exe start all | stop all    日志: {Path.Combine(engine.Root.LogsDir)}");
    }

    private static string? GetOptionValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        foreach (var a in args)
            if (a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return a[(name.Length + 1)..];
        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
}
