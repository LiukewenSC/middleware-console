namespace MiddlewareConsole.Core;

/// <summary>程序自身日志：logs\middleware-console\middleware-console.log，超过阈值轮转，永不抛出。</summary>
public sealed class DevLog : IDisposable
{
    private readonly object _gate = new();
    private readonly string _dir;
    private const long MaxBytes = 2 * 1024 * 1024;
    private const int KeepFiles = 3;

    public DevLog(RootContext root)
    {
        _dir = root.ToolLogDir;
        try { Directory.CreateDirectory(_dir); } catch { }
    }

    private string CurrentFile => Path.Combine(_dir, "middleware-console.log");

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message} {ex.GetType().Name}: {ex.Message}");

    private void Write(string level, string message)
    {
        try
        {
            lock (_gate)
            {
                RotateIfNeeded();
                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(CurrentFile, line, System.Text.Encoding.UTF8);
            }
        }
        catch { /* 日志失败不能阻断主流程 */ }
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

    public void Dispose() { }
}
