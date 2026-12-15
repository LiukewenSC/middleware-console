namespace MiddlewareConsole.Ui;

/// <summary>统一的颜色、字体与尺寸，避免各页面各写一套导致界面杂乱。</summary>
public static class Theme
{
    public static readonly Color Background = Color.FromArgb(244, 246, 249);
    public static readonly Color Card = Color.White;
    public static readonly Color CardAlt = Color.FromArgb(250, 251, 252);
    public static readonly Color Border = Color.FromArgb(226, 230, 236);
    public static readonly Color Text = Color.FromArgb(32, 36, 42);
    public static readonly Color Muted = Color.FromArgb(110, 118, 128);
    public static readonly Color Green = Color.FromArgb(30, 150, 80);
    public static readonly Color GreenHover = Color.FromArgb(24, 128, 68);
    public static readonly Color GreenSoft = Color.FromArgb(232, 246, 238);
    public static readonly Color Red = Color.FromArgb(198, 60, 60);
    public static readonly Color RedSoft = Color.FromArgb(252, 238, 238);
    public static readonly Color Amber = Color.FromArgb(188, 126, 18);
    public static readonly Color AmberSoft = Color.FromArgb(253, 246, 230);
    public static readonly Color GrayDot = Color.FromArgb(166, 172, 180);
    public static readonly Color Hover = Color.FromArgb(238, 241, 245);
    public static readonly Color Disabled = Color.FromArgb(233, 235, 238);

    // 静态字体为进程级共享资源：只读不释放（任何地方都不要 Dispose 它们）。
    public static readonly Font H1 = new("Microsoft YaHei UI", 17f, FontStyle.Bold);
    public static readonly Font H2 = new("Microsoft YaHei UI", 12f, FontStyle.Bold);
    public static readonly Font H3 = new("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
    public static readonly Font Body = new("Microsoft YaHei UI", 9.5f);
    public static readonly Font Small = new("Microsoft YaHei UI", 8.5f);
    public static readonly Font Mono = new("Consolas", 9f);
    public static readonly Font MonoSmall = new("Consolas", 8.5f);
    public static readonly Font ButtonFont = new("Microsoft YaHei UI", 9f);

    public const int CardRadius = 10;
    public const int PagePadding = 24;
    public const int CardGap = 14;
}
