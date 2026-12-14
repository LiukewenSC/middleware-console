namespace MiddlewareConsole.Core;

/// <summary>
/// 跨进程操作锁：组件启停/安装共用的命名信号量，以及串行化所有安装/修复/移除的全局门。
/// 注意：命名信号量不是线程亲和的，因此可以跨 await 持有/释放；调用方必须在 finally 中配对释放。
/// </summary>
public static class CrossProcessGate
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Semaphore> ComponentGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Semaphore ProvisionGate = new(1, 1, @"Local\MiddlewareConsole.Provision");

    public static bool TryEnterComponent(string id)
    {
        var gate = GetComponentGate(id);
        return gate.WaitOne(0);
    }

    public static void ExitComponent(string id)
    {
        GetComponentGate(id).Release();
    }

    public static bool TryEnterProvision() => ProvisionGate.WaitOne(0);

    public static void ExitProvision() => ProvisionGate.Release();

    private static Semaphore GetComponentGate(string id)
    {
        lock (Sync)
        {
            if (!ComponentGates.TryGetValue(id, out var gate))
            {
                gate = new Semaphore(1, 1, $@"Local\MiddlewareConsole.Op.{id}");
                ComponentGates[id] = gate;
            }
            return gate;
        }
    }
}
