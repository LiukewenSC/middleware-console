namespace MiddlewareConsole.Core;

/// <summary>程序自身日志：logs\middleware-console\middleware-console.log，超过阈值轮转，永不抛出。</summary>
public sealed class DevLog : IDisposable
{
    private readonly object _gate = new();
    private readonly string _dir;
    /// <summary>跨进程互斥（GUI 与 CLI 同写一个日志文件）：轮转+追加串行化；创建失败时退化为进程内锁。</summary>
    private readonly Mutex? _processMutex;
    private const long MaxBytes = 2 * 1024 * 1024;
    private const int KeepFiles = 3;

    public DevLog(RootContext root)
    {
        _dir = root.ToolLogDir;
        try { Directory.CreateDirectory(_dir); } catch { }
        try { _processMutex = new Mutex(false, $@"Local\MiddlewareConsole.DevLog.{root.StableHash()}"); }
        catch { _processMutex = null; }
    }

    private string CurrentFile => Path.Combine(_dir, "middleware-console.log");

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string message)
    {
        var acquired = false;
        try
        {
            if (_processMutex is not null)
            {
                try { acquired = _processMutex.WaitOne(1000); }
                catch { acquired = false; }
            }
            lock (_gate)
            {
                RotateIfNeeded();
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}";
                // FileShare.ReadWrite + 有限重试：另一进程短暂持有句柄时不丢行。
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        using var fs = new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        var bytes = System.Text.Encoding.UTF8.GetBytes(line);
                        fs.Write(bytes, 0, bytes.Length);
                        break;
                    }
                    catch (IOException) when (attempt < 3)
                    {
                        Thread.Sleep(50);
                    }
                }
            }
        }
        catch { /* 日志失败不能阻断主流程 */ }
        finally
        {
            if (acquired)
            {
                try { _processMutex?.ReleaseMutex(); } catch { }
            }
        }
    }

    private void RotateIfNeeded()
    {
        var file = CurrentFile;
        if (!File.Exists(file)) return;
        if (new FileInfo(file).Length < MaxBytes) return;
        for (var i = KeepFiles; i >= 1; i--)
        {
            var src = i == 1 ? file : Path.Combine(_dir, $"middleware-console.{i - 1}.log");
            var dst = Path.Combine(_dir, $"middleware-console.{i}.log");
            try
            {
                if (File.Exists(src)) File.Move(src, dst, true);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        try { _processMutex?.Dispose(); } catch { }
    }
}
