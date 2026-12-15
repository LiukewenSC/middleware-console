using System.Diagnostics;
using System.Reflection;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Ui;

/// <summary>
/// 主窗体：首页总览 + 每个中间件独立页（连接、配置、日志）+ 设置。
/// 视觉上使用浅灰背景、白色圆角卡片、绿色主操作和自绘标签栏。
/// </summary>
public sealed partial class MainForm : Form
{
    private readonly AppEngine _engine;
    private readonly UiSettings _settings;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly NavTabs _nav = new();
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 8000 };
    private NotifyIcon? _tray;
    private ContextMenuStrip? _trayMenu;
    private bool _exiting;
    private bool _refreshing;
    private bool _startupChecked;
    private bool _provisioning;
    private readonly bool _headlessTest;
    /// <summary>进行中的生命周期/安装/保存操作数（Operations 层递增），退出守卫据此拦截。</summary>
    private int _inFlightOps;

    private ComponentSnapshot[] _snapshots = [];
    private readonly Dictionary<string, HomeCardUi> _homeCards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ComponentPageUi> _componentPages = new(StringComparer.OrdinalIgnoreCase);

    private Label _homeSummary = null!;
    private Label _statusMessage = null!;
    private Label _globalSummary = null!;
    private TextBox _settingsInfo = null!;
    private RadioButton _radioTray = null!;
    private RadioButton _radioExit = null!;

    private sealed class HomeCardUi
    {
        public required CardPanel Card { get; init; }
        public required StatusDot Dot { get; init; }
        public required Label Name { get; init; }
        public required Label Connection { get; init; }
        public required Label Status { get; init; }
        public required PillButton Action { get; init; }
        public required PillButton Config { get; init; }
    }

    private sealed class ComponentPageUi
    {
        public required ComponentDescriptor Descriptor { get; init; }
        public required Panel Page { get; init; }
        public required StatusDot Dot { get; init; }
        public required Label Title { get; init; }
        public required Label State { get; init; }
        public required TextBox Connection { get; init; }
        public required Label Estimate { get; init; }
        public required Panel ConfigRows { get; init; }
        public required Label NotInstalledHint { get; init; }
        public CardPanel ConfigCard { get; set; } = null!;
        public TableLayoutPanel ConfigGrid { get; set; } = null!;
        public TableLayoutPanel ConfigBottom { get; set; } = null!;
        public required TextBox Diagnostics { get; init; }
        public required PillButton Start { get; init; }
        public required PillButton Stop { get; init; }
        public required PillButton Restart { get; init; }
        public required PillButton Install { get; init; }
        public required PillButton Repair { get; init; }
        public required PillButton Remove { get; init; }
        public required PillButton Save { get; init; }
        public required PillButton SaveRestart { get; init; }
        public required PillButton Copy { get; init; }
        public required PillButton OpenConfig { get; init; }
        public required PillButton RefreshLog { get; init; }
        public readonly Dictionary<string, Control> Inputs = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Baseline = new(StringComparer.OrdinalIgnoreCase);
    }

    public MainForm(AppEngine engine, bool headlessTest = false)
    {
        _headlessTest = headlessTest;
        _engine = engine;
        _settings = UiSettings.Load(engine.Root);
        DoubleBuffered = true;
        BuildUi();
        RestoreWindow();
        _timer.Tick += (_, _) => SafeRefresh();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (IsHandleCreated)
        {
            // 只请求重绘，不同步 Update() 强刷：拖拽缩放时逐帧强刷会卡住窗口。
            Invalidate(true);
        }
    }
    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_startupChecked) return;
        _startupChecked = true;
        if (_settings.SelectedTab is >= 0 and <= 5) _nav.SelectedIndex = _settings.SelectedTab;
        RefreshSettingsPage();
        RefreshUi();
        foreach (var d in Descriptors.Services) LoadComponentConfig(d.Id, reload: false);
        OnNavChanged();
        _timer.Start();
        if (!_headlessTest)
        {
            if (_engine.State.SchemaTooNew)
                CheckStateSchemaOnStartup();
            else
            {
                CheckPathPlanOnStartup();
                CheckConstraintsOnStartup();
            }
            CheckConfigErrorsOnStartup();
        }
    }

    /// <summary>自检等场景使用：置退出标记后 Close 不会走托盘隐藏分支。</summary>
    public void RequestExit() => _exiting = true;

    /// <summary>有安装/重启等操作在途时退出会把进程截在半路；确认后才放行强制退出。</summary>
    private bool ConfirmForceExit()
    {
        if (_inFlightOps == 0) return true;
        var choice = Dialogs.Choose(this, "操作正在进行",
            $"当前有 {_inFlightOps} 个操作正在执行（安装/修复/保存重启等）。直接退出可能中断到一半，留下未完成的安装状态。\r\n\r\n继续等待，或强制退出？",
            ["继续等待", "强制退出"]);
        return choice == "强制退出";
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 先同步单选框状态再判断：否则设置页刚选的“直接退出”要第二次点 ✕ 才生效。
        CaptureSettings();
        var willExit = _exiting || !_settings.CloseToTray;
        if (willExit && !_exiting && !ConfirmForceExit())
        {
            e.Cancel = true;
            return;
        }
        if (!_exiting && _settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_settings.FirstRunHintShown)
            {
                _settings.FirstRunHintShown = true;
                _settings.Save(_engine.Root);
                try { _tray?.ShowBalloonTip(3000); } catch { }
            }
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        _toolTip.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Icon?.Dispose();
            _tray.Dispose();
            _tray = null;
        }
        _trayMenu?.Dispose();
        _trayMenu = null;
        Icon?.Dispose();
        base.OnFormClosed(e);
    }

    public void ShowFromExternalLaunch()
    {
        if (InvokeRequired) { BeginInvoke(ShowFromExternalLaunch); return; }
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void ExitProgram()
    {
        if (!ConfirmForceExit()) return;
        _exiting = true;
        CaptureSettings();
        Close();
    }

    private void CaptureSettings()
    {
        _settings.CloseToTray = _radioTray?.Checked ?? _settings.CloseToTray;
        _settings.SelectedTab = _nav.SelectedIndex;
        if (WindowState == FormWindowState.Normal)
        {
            _settings.WindowX = Location.X;
            _settings.WindowY = Location.Y;
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
        }
        _settings.Save(_engine.Root);
    }

    private void RestoreWindow()
    {
        if (_settings.WindowWidth is > 800 && _settings.WindowHeight is > 500)
        {
            var rect = new Rectangle(_settings.WindowX ?? 80, _settings.WindowY ?? 60,
                _settings.WindowWidth.Value, _settings.WindowHeight.Value);
            var screen = Screen.FromRectangle(rect).WorkingArea;
            if (screen.IntersectsWith(rect))
            {
                rect.Width = Math.Min(rect.Width, screen.Width);
                rect.Height = Math.Min(rect.Height, screen.Height);
                rect.X = Math.Clamp(rect.X, screen.Left, screen.Right - rect.Width);
                rect.Y = Math.Clamp(rect.Y, screen.Top, screen.Bottom - rect.Height);
                StartPosition = FormStartPosition.Manual;
                Bounds = rect;
            }
        }
    }
}
