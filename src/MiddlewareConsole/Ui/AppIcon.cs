namespace MiddlewareConsole.Ui;

/// <summary>从 exe 的内嵌应用图标（csproj ApplicationIcon）加载窗口/托盘图标。</summary>
public static class AppIcon
{
    public static Icon Load(int size = 32)
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                using var extracted = Icon.ExtractAssociatedIcon(path);
                if (extracted is not null) return new Icon(extracted, new Size(size, size));
            }
        }
        catch { /* 取不到 exe 图标时回退到系统默认图标 */ }
        return SystemIcons.Application;
    }
}
