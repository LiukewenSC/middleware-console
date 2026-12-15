namespace MiddlewareConsole.Core;

/// <summary>
/// 跨进程操作锁：组件启停/安装共用的命名信号量，以及串行化所有安装/修复/移除的全局门。
/// 注意：命名信号量不是线程亲和的，因此可以跨 await 持有/释放；调用方必须在 finally 中配对释放。
/// 门名包含运行时根的稳定哈希：同一台机器上两个不同运行时根互不阻塞，同一根的 GUI/CLI 仍互相 exclusion。
/// 仍为 Local\ 命名空间（会话内可见）；不同 Windows 会话之间不互斥（Global\ 需要额外权限）。
/// </summary>
public static class CrossProcessGate
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Semaphore> ComponentGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Semaphore> ProvisionGates = new(StringComparer.OrdinalIgnoreCase);

    private static string Scope(string rootPath) => new RootContext(rootPath).StableHash();

    public static bool TryEnterComponent(string rootPath, string id)
    {
        var gate = GetGate(ComponentGates, $"Local\\MiddlewareConsole.Op.{Scope(rootPath)}.{id}");
        return gate.WaitOne(0);
    }

    public static void ExitComponent(string rootPath, string id)
    {
        var gate = GetGate(ComponentGates, $"Local\\MiddlewareConsole.Op.{Scope(rootPath)}.{id}");
        ReleaseQuietly(gate);
    }

    public static bool TryEnterProvision(string rootPath)
    {
        var gate = GetGate(ProvisionGates, $"Local\\MiddlewareConsole.Provision.{Scope(rootPath)}");
        return gate.WaitOne(0);
    }

    public static void ExitProvision(string rootPath)
    {
        var gate = GetGate(ProvisionGates, $"Local\\MiddlewareConsole.Provision.{Scope(rootPath)}");
        ReleaseQuietly(gate);
    }

    /// <summary>误配对释放（计数已满）时只吞 SemaphoreFullException，避免 finally 里的释放掩盖真实结果。</summary>
    private static void ReleaseQuietly(Semaphore gate)
    {
        try { gate.Release(); }
        catch (SemaphoreFullException) { }
    }

    private static Semaphore GetGate(Dictionary<string, Semaphore> gates, string name)
    {
        lock (Sync)
        {
            if (!gates.TryGetValue(name, out var gate))
            {
                gate = new Semaphore(1, 1, name);
                gates[name] = gate;
            }
            return gate;
        }
    }
}
