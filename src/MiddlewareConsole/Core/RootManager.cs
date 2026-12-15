namespace MiddlewareConsole.Core;

public sealed record PathRepairEntry(
    string ComponentId,
    string FileRel,
    int LineIndex,
    string ConfigKey,
    string OldValue,
    string NewValue,
    PathKeyDef Def);

public sealed record PathConstraints(List<string> Errors, List<string> Warnings)
{
    public bool HasErrors => Errors.Count > 0;
}

/// <summary>根路径快照比对、搬家修复计划与路径约束检查。</summary>
public sealed class RootManager
{
    private readonly RootContext _root;
    private readonly ConfigStore _config;
    private readonly DevLog _log;

    public RootManager(RootContext root, ConfigStore config, DevLog log)
    {
        _root = root;
        _config = config;
        _log = log;
    }

    private static string Norm(string s) => s.Trim().Trim('"').Replace('\\', '/').TrimEnd('/');

    /// <summary>按描述符的期望路径生成修复计划（不写文件）。</summary>
    public IReadOnlyList<PathRepairEntry> BuildRepairPlan()
    {
        var plan = new List<PathRepairEntry>();
        foreach (var svc in Descriptors.Services)
        {
            foreach (var pk in svc.PathKeys)
            {
                var configPath = Path.Combine(_root.RootPath, pk.FileRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(configPath)) continue;
                var doc = _config.GetDocument(pk.FileRel, pk.Format);
                if (doc is null) continue;
                var expected = pk.Expected(_root);
                // 重复路径行须逐处比对：只看首行会漏掉后行指向旧根的情况（后行生效）。
                var raws = doc.GetAllValues(pk.ConfigKey, pk.Section);
                var lineIndexes = doc.FindLineIndexes(pk.ConfigKey, pk.Section);
                for (var i = 0; i < raws.Count; i++)
                {
                    if (string.Equals(Norm(raws[i]), Norm(expected), StringComparison.OrdinalIgnoreCase)) continue;
                    plan.Add(new PathRepairEntry(svc.Id, pk.FileRel,
                        i < lineIndexes.Count ? lineIndexes[i] : -1, pk.ConfigKey, raws[i], expected, pk));
                }
            }
        }
        return plan;
    }

    /// <summary>
    /// 应用修复计划：要求无组件运行；逐项重写路径字段并清理运行态文件。
    /// </summary>
    public void ApplyRepairPlan(IReadOnlyList<PathRepairEntry> plan, Func<bool> anyComponentRunning)
    {
        if (anyComponentRunning())
            throw new InvalidOperationException("有组件正在运行，请先停止全部组件再修复路径（运行中改数据路径有数据风险）");

        foreach (var entry in plan)
        {
            // 逐项复查：修复耗时期间若有人手动拉起组件，运行中改 datadir/path.data 有数据风险。
            if (anyComponentRunning())
                throw new InvalidOperationException("修复期间检测到组件开始运行，已中止后续路径修复（已改的项可重跑修复继续）");
            _config.SetPathValue(entry.Def, entry.NewValue);
            _log.Info($"搬家修复：{entry.FileRel} 的 {entry.ConfigKey} 已更新为 {entry.NewValue}");
        }

        // 清理陈旧运行态：PID 文件与临时启动脚本记录的是旧根路径。
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root.RunDir, "*.pid")) File.Delete(f);
            foreach (var f in Directory.EnumerateFiles(_root.RunDir, "*-launch.cmd")) File.Delete(f);
        }
        catch { }
    }

    public PathConstraints CheckConstraints()
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var root = _root.RootPath;

        if (root.StartsWith(@"\\", StringComparison.Ordinal))
            warnings.Add("根目录是网络路径（UNC），部分组件对网络路径支持有限，推荐使用本地磁盘目录");

        foreach (var env in new[] { "ProgramFiles", "ProgramFiles(x86)" })
        {
            var pf = Environment.GetEnvironmentVariable(env);
            if (string.IsNullOrWhiteSpace(pf)) continue;
            var normalizedRoot = RootContext.Normalize(root);
            var normalizedPf = RootContext.Normalize(pf);
            // 目录边界比较：“C:\Program Files2” 不是系统目录的孩子。
            if (normalizedRoot.Equals(normalizedPf, StringComparison.OrdinalIgnoreCase) ||
                normalizedRoot.StartsWith(normalizedPf + "\\", StringComparison.OrdinalIgnoreCase))
                errors.Add("根目录位于系统目录下，普通用户不可写，请换到可写目录（不要放 Program Files）");
        }

        if (root.Length > 180)
            errors.Add($"根路径过长（{root.Length} 字符），组件文件可能超过 Windows 路径限制，请缩短路径");
        else if (root.Length > 120)
            warnings.Add($"根路径较长（{root.Length} 字符），部分组件（尤其 Elasticsearch）可能受路径长度限制");

        var probe = Path.Combine(root, $".root-write-test-{Guid.NewGuid():N}");
        try
        {
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch
        {
            errors.Add("根目录不可写，请换到普通用户可写的目录");
            try { if (File.Exists(probe)) File.Delete(probe); } catch { }
        }

        return new PathConstraints(errors, warnings);
    }

    /// <summary>根目录外状态清单（界面/文档共用说明）。</summary>
    public static string[] ExternalStateNotes(RootContext root) =>
    [
        $"Erlang cookie：已实测通过 RABBITMQ_ERLANG_COOKIE 收敛到根目录内（{Path.Combine(root.AppDir, "erlang-cookie", ".erlang.cookie")}），节点与 rabbitmqctl 在本程序启动时都使用该值（把 %USERPROFILE%\\.erlang.cookie 改成错误值后仍能停节点）。Erlang 可能仍在用户目录维护同名文件，但经本程序启停时以根目录内值为准；用旧脚本直启时读用户目录文件，两处应保持一致。删除根目录后用户目录文件仍残留，节点停止时可删、下次启动重建。",
        "桌面/任务栏快捷方式：属于用户外壳，不是程序依赖，不入仓。",
    ];
}
