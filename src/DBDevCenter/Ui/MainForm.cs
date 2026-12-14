using System.Diagnostics;
using DBDevCenter.Core;

namespace DBDevCenter.Ui;

/// <summary>主窗体：组件页（列表+详情）/ 资源页（托管键与预设）/ 设置页，含托盘。</summary>
public sealed class MainForm : Form
{
    private readonly AppEngine _engine;
    private readonly UiSettings _settings;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private NotifyIcon? _tray;
    private bool _exiting;
    private bool _refreshing;
    private bool _startupChecked;

    private ComponentSnapshot[] _snapshots = [];
    private string? _selectedId;
    private readonly Dictionary<string, OperationProgress> _opProgress = new(StringComparer.OrdinalIgnoreCase);

    // 组件页
    private readonly Dictionary<string, RowUi> _rows = [];
    private Label _rootLabel = null!;
    private Label _pathWarnLabel = null!;
    private Label _totalLabel = null!;
    private Label _detailTitle = null!;
    private Label _detailState = null!;
    private TextBox _detailConnection = null!;
    private Label _detailPaths = null!;
    private TextBox _detailDiag = null!;
    private Button _btnStart = null!, _btnStop = null!, _btnRestart = null!;
    private Button _btnInstall = null!, _btnLocalInstall = null!, _btnRepair = null!, _btnRemove = null!;

    // 资源页
    private readonly Dictionary<string, ResUi> _resources = [];
    private readonly Dictionary<string, string> _baseline = new(StringComparer.OrdinalIgnoreCase);
    private Label _estimateLabel = null!;
    private Panel _resourceList = null!;
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 8000 };

    // 设置页
    private RadioButton _radioTray = null!, _radioExit = null!;
    private TextBox _settingsInfo = null!;

    private sealed class RowUi
    {
        public required Panel Panel { get; init; }
        public required Label Name { get; init; }
        public required Label Meta { get; init; }
        public required Label Status { get; init; }
        public required Button Main { get; init; }
        public required ProgressBar Progress { get; init; }
    }

    private sealed class ResUi
    {
        public required ManagedKeyDef Def { get; init; }
        public NumericUpDown? Num { get; init; }
        public ComboBox? Combo { get; init; }
    }

    public MainForm(AppEngine engine)
    {
        _engine = engine;
        _settings = UiSettings.Load(engine.Root);
        _selectedId = _settings.SelectedComponent;
        BuildUi();
        RestoreWindow();
        _timer.Tick += OnTimerTick;
    }

    // ---------------------------------------------------------------- 布局

    private static Font UiFont(float size = 9f, FontStyle style = FontStyle.Regular) =>
        new("Microsoft YaHei UI", size, style);

    private static Label MakeLabel(string text, float size = 9f, FontStyle style = FontStyle.Regular, Color? color = null)
    {
        var lbl = new Label { Text = text, AutoSize = true, Font = UiFont(size, style) };
        if (color is not null) lbl.ForeColor = color.Value;
        return lbl;
    }

    private static Button MakeButton(string text, EventHandler onClick)
    {
        var btn = new Button { Text = text, Font = UiFont(), AutoSize = false, Height = 30, Margin = new Padding(3) };
        btn.Click += onClick;
        return btn;
    }

    private TabControl _tabs = null!;

    private void BuildUi()
    {
        Text = "DB Dev Center";
        Font = UiFont();
        ClientSize = new Size(1040, 650);
        MinimumSize = new Size(880, 560);
        AutoScaleMode = AutoScaleMode.Dpi;
        Icon = SystemIcons.Application;

        _tabs = new TabControl { Dock = DockStyle.Fill, Font = UiFont() };
        var tabComponents = new TabPage("组件服务");
        var tabResources = new TabPage("资源配置");
        var tabSettings = new TabPage("设置");
        _tabs.TabPages.Add(tabComponents);
        _tabs.TabPages.Add(tabResources);
        _tabs.TabPages.Add(tabSettings);
        Controls.Add(_tabs);

        BuildComponentsTab(tabComponents);
        BuildResourcesTab(tabResources);
        BuildSettingsTab(tabSettings);
        BuildTray();
    }

    private void BuildComponentsTab(TabPage tab)
    {
        var rootPanel = new Panel { Dock = DockStyle.Top, Height = 30, Padding = new Padding(10, 6, 10, 0) };
        _rootLabel = MakeLabel($"根目录：{_engine.Root.RootPath}");
        rootPanel.Controls.Add(_rootLabel);
        _pathWarnLabel = MakeLabel("", 9f, FontStyle.Bold, Color.FromArgb(196, 130, 20));
        _pathWarnLabel.Location = new Point(430, 6);
        rootPanel.Controls.Add(_pathWarnLabel);
        tab.Controls.Add(rootPanel);

        var bottom = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 48,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(10, 7, 10, 7),
        };
        var btnStartAll = MakeButton("全部启动", async (_, _) => await RunStartAllAsync());
        btnStartAll.Width = 110;
        var btnStopAll = MakeButton("全部停止", async (_, _) => await RunStopAllAsync());
        btnStopAll.Width = 110;
        var btnRefresh = MakeButton("刷新状态", (_, _) => RefreshUi(engineRefresh: true));
        btnRefresh.Width = 100;
        var btnOpenLogs = MakeButton("打开日志目录", (_, _) => OpenInExplorer(_engine.Root.LogsDir, select: false));
        btnOpenLogs.Width = 110;
        _totalLabel = MakeLabel("合计内存：-");
        _totalLabel.Margin = new Padding(12, 7, 0, 0);
        bottom.Controls.AddRange([btnStartAll, btnStopAll, btnRefresh, btnOpenLogs, _totalLabel]);
        tab.Controls.Add(bottom);

        // 用 TableLayoutPanel 固定左列表宽度，右侧详情自适应；避免 SplitContainer 在
        // 构造期把 Panel2 压成 0 宽（FixedPanel + 初始尺寸的坑）。
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(0),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 580));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        tab.Controls.Add(layout);
        layout.SendToBack(); // Fill 放最底层，顶部/底部栏先占位

        var listPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(8),
        };
        layout.Controls.Add(listPanel, 0, 0);

        foreach (var d in Descriptors.Services)
        {
            listPanel.Controls.Add(BuildComponentRow(d).Panel);
        }

        var detailHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0) };
        layout.Controls.Add(detailHost, 1, 0);
        BuildDetailPanel(detailHost);
    }

    private RowUi BuildComponentRow(ComponentDescriptor d)
    {
        var panel = new Panel { Width = 548, Height = 82, Margin = new Padding(4), BorderStyle = BorderStyle.FixedSingle };
        var name = MakeLabel(d.Name, 11f, FontStyle.Bold);
        name.Location = new Point(12, 6);
        var meta = MakeLabel(d.Description, 8.5f, FontStyle.Regular, Color.FromArgb(110, 110, 110));
        meta.AutoSize = false;
        meta.AutoEllipsis = true;
        meta.Location = new Point(12, 30);
        meta.Size = new Size(420, 18);
        meta.TextAlign = ContentAlignment.MiddleLeft;
        var status = MakeLabel("检查中...", 9f);
        status.Location = new Point(12, 52);
        var progress = new ProgressBar { Location = new Point(12, 70), Width = 300, Height = 6, Visible = false };
        var main = new Button { Text = "启动", Font = UiFont(), Width = 84, Height = 32, Location = new Point(448, 24) };
        main.Click += async (_, _) => await OnRowMainButtonAsync(d.Id);
        panel.Controls.AddRange([name, meta, status, progress, main]);

        void SelectOnClick(object? sender, EventArgs e)
        {
            _selectedId = d.Id;
            UpdateDetail();
        }
        panel.Click += SelectOnClick;
        name.Click += SelectOnClick;
        meta.Click += SelectOnClick;
        status.Click += SelectOnClick;

        var row = new RowUi { Panel = panel, Name = name, Meta = meta, Status = status, Main = main, Progress = progress };
        _rows[d.Id] = row;
        return row;
    }

    private void BuildDetailPanel(Panel host)
    {
        host.Padding = new Padding(14, 10, 12, 10);
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 154));
        host.Controls.Add(root);

        _detailTitle = MakeLabel("未选择组件", 13f, FontStyle.Bold);
        _detailTitle.Margin = new Padding(0, 0, 0, 4);
        _detailState = MakeLabel("", 9f);
        _detailState.Margin = new Padding(0, 0, 0, 6);
        _detailConnection = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            Font = UiFont(8.5f),
            BorderStyle = BorderStyle.None,
            BackColor = SystemColors.Control,
            Margin = new Padding(0, 0, 0, 6),
        };
        _detailPaths = MakeLabel("", 8.5f, FontStyle.Regular, Color.Gray);
        _detailPaths.AutoSize = true;
        _detailPaths.Margin = new Padding(0, 0, 0, 6);
        _detailDiag = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = UiFont(8.5f),
            PlaceholderText = "诊断信息（启动/安装失败时显示最近日志）",
            Margin = new Padding(0, 0, 0, 8),
        };

        var buttons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 4,
            Margin = new Padding(0),
        };
        for (var i = 0; i < 3; i++) buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        for (var i = 0; i < 4; i++) buttons.RowStyles.Add(new RowStyle(SizeType.Percent, 25f));

        _btnStart = MakeButton("启动", async (_, _) => await RunForSelectedAsync("start"));
        _btnStop = MakeButton("停止", async (_, _) => await RunForSelectedAsync("stop"));
        _btnRestart = MakeButton("重启", async (_, _) => await RunForSelectedAsync("restart"));
        _btnInstall = MakeButton("安装", async (_, _) => await RunInstallAsync(local: false));
        _btnLocalInstall = MakeButton("本地安装...", async (_, _) => await RunInstallAsync(local: true));
        _btnRepair = MakeButton("修复", async (_, _) => await RunInstallAsync(local: false, repair: true));
        _btnRemove = MakeButton("移除...", async (_, _) => await RunRemoveAsync());
        var btnLog = MakeButton("日志", (_, _) => OpenComponentLog());
        var btnData = MakeButton("数据目录", (_, _) => OpenComponentDataDir());
        var btnConfig = MakeButton("程序目录", (_, _) => OpenComponentProgramDir());
        foreach (var b in new[] { _btnStart, _btnStop, _btnRestart, _btnInstall, _btnLocalInstall, _btnRepair, _btnRemove, btnLog, btnData, btnConfig })
        {
            b.Dock = DockStyle.Fill;
            b.Margin = new Padding(2);
            buttons.Controls.Add(b);
        }

        root.Controls.Add(_detailTitle, 0, 0);
        root.Controls.Add(_detailState, 0, 1);
        root.Controls.Add(_detailConnection, 0, 2);
        root.Controls.Add(_detailPaths, 0, 3);
        root.Controls.Add(_detailDiag, 0, 4);
        root.Controls.Add(buttons, 0, 5);
    }

    private void BuildResourcesTab(TabPage tab)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        tab.Controls.Add(grid);

        var presetPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 8, 10, 4) };
        presetPanel.Controls.Add(MakeLabel("内存预设："));
        var presetLow = MakeButton("省内存", (_, _) => ApplyPreset(0));
        presetLow.Location = new Point(84, 6); presetLow.Width = 90;
        var presetDef = MakeButton("默认", (_, _) => ApplyPreset(1));
        presetDef.Location = new Point(182, 6); presetDef.Width = 90;
        var presetPerf = MakeButton("性能", (_, _) => ApplyPreset(2));
        presetPerf.Location = new Point(280, 6); presetPerf.Width = 90;
        var btnReload = MakeButton("从文件重新读取", (_, _) => { RebuildResourceRows(); });
        btnReload.Location = new Point(380, 6); btnReload.Width = 140;
        presetPanel.Controls.AddRange([presetLow, presetDef, presetPerf, btnReload]);
        grid.Controls.Add(presetPanel, 0, 0);

        _resourceList = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(10) };
        grid.Controls.Add(_resourceList, 0, 1);

        var bottom = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10) };
        _estimateLabel = MakeLabel("预计空闲占用：-");
        _estimateLabel.Location = new Point(10, 4);
        var btnSave = MakeButton("保存配置", async (_, _) => await SaveResourcesAsync(restart: false));
        btnSave.Location = new Point(10, 36); btnSave.Width = 150;
        var btnSaveRestart = MakeButton("保存并重启受影响组件", async (_, _) => await SaveResourcesAsync(restart: true));
        btnSaveRestart.Location = new Point(168, 36); btnSaveRestart.Width = 200;
        var hint = MakeLabel("只改写文件中的托管键行，其余配置仍由各组件配置文件负责。", 8.5f);
        hint.Location = new Point(380, 42);
        hint.ForeColor = Color.Gray;
        bottom.Controls.AddRange([_estimateLabel, btnSave, btnSaveRestart, hint]);
        grid.Controls.Add(bottom, 0, 2);
    }

    private static bool IsPortKey(ManagedKeyDef def) => def.Kind is "Port" or "HostPort";

    /// <summary>只为已安装组件重建配置行（未安装组件没有可信的当前值）。</summary>
    private void RebuildResourceRows()
    {
        if (_resourceList is null) return;
        _resourceList.SuspendLayout();
        _resourceList.Controls.Clear();
        _resources.Clear();
        var y = 6;

        Label AddTitle(string text)
        {
            var l = MakeLabel(text, 10.5f, FontStyle.Bold);
            l.Location = new Point(10, y);
            _resourceList.Controls.Add(l);
            y += 30;
            return l;
        }

        void AddRow(ManagedKeyDef def, Control editor, string unit)
        {
            var svc = Descriptors.ById(def.ComponentId)!;
            var label = MakeLabel($"{svc.Name} · {def.Label}");
            label.Location = new Point(16, y + 4);
            _resourceList.Controls.Add(label);
            editor.Location = new Point(330, y);
            _toolTip.SetToolTip(editor, $"{def.ConfigKey}（{def.FileRel}）");
            _resourceList.Controls.Add(editor);
            if (unit.Length > 0)
            {
                var unitLabel = MakeLabel(unit);
                unitLabel.Location = new Point(496, y + 4);
                _resourceList.Controls.Add(unitLabel);
            }
            var note = MakeLabel("需重启");
            note.Location = new Point(566, y + 4);
            note.ForeColor = Color.Gray;
            _resourceList.Controls.Add(note);
            y += 34;
        }

        var installed = Descriptors.Services.Where(s => File.Exists(s.ExePath(_engine.Root))).ToList();
        if (installed.Count == 0)
        {
            AddTitle("尚未安装任何组件");
            var hint = MakeLabel("安装组件后，这里会出现可调整的内存、策略与端口项。", 9f);
            hint.Location = new Point(16, y);
            hint.ForeColor = Color.Gray;
            _resourceList.Controls.Add(hint);
            y += 30;
            UpdateEstimate();
            _resourceList.ResumeLayout();
            return;
        }

        AddTitle("内存与策略（修改后需重启对应组件生效）");
        foreach (var svc in installed)
        {
            foreach (var def in svc.ManagedKeys.Where(k => !IsPortKey(k)))
            {
                if (def.Kind == "Enum")
                {
                    var combo = new ComboBox
                    {
                        Width = 170,
                        DropDownStyle = ComboBoxStyle.DropDownList,
                        Font = UiFont(9f),
                    };
                    combo.Items.AddRange(def.Options!.Cast<object>().ToArray());
                    combo.SelectedIndexChanged += (_, _) => UpdateEstimate();
                    _resources[def.Id] = new ResUi { Def = def, Combo = combo };
                    AddRow(def, combo, "");
                }
                else
                {
                    var num = new NumericUpDown
                    {
                        Width = 150,
                        Minimum = (decimal)def.Min,
                        Maximum = (decimal)def.Max,
                        DecimalPlaces = 0,
                        Increment = def.Kind == "HeapMB" ? 256 : 16,
                        Font = UiFont(9f),
                        ThousandsSeparator = false,
                    };
                    num.ValueChanged += (_, _) => UpdateEstimate();
                    _resources[def.Id] = new ResUi { Def = def, Num = num };
                    AddRow(def, num, def.UnitLabel);
                }
            }
        }

        y += 8;
        AddTitle("端口（保存前会检查是否被占用）");
        foreach (var svc in installed)
        {
            foreach (var def in svc.ManagedKeys.Where(IsPortKey))
            {
                var num = new NumericUpDown
                {
                    Width = 150,
                    Minimum = (decimal)def.Min,
                    Maximum = (decimal)def.Max,
                    DecimalPlaces = 0,
                    Increment = 1,
                    Font = UiFont(9f),
                    ThousandsSeparator = false,
                };
                _resources[def.Id] = new ResUi { Def = def, Num = num };
                AddRow(def, num, "");
            }
        }

        _resourceList.ResumeLayout();
        RefreshResources();
    }

    private void BuildSettingsTab(TabPage tab)
    {
        var panel = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(14) };
        tab.Controls.Add(panel);
        var y = 10;

        void Add(Control c, int dy)
        {
            c.Location = new Point(14, y);
            panel.Controls.Add(c);
            y += dy;
        }

        Add(MakeLabel("本地运行时根目录", 10.5f, FontStyle.Bold), 24);
        var rootBox = new TextBox { Text = _engine.Root.RootPath, ReadOnly = true, Width = 560, Font = UiFont(9f) };
        Add(rootBox, 36);
        var btnOpenRoot = MakeButton("打开根目录", (_, _) => OpenInExplorer(_engine.Root.RootPath, select: false));
        btnOpenRoot.Width = 120;
        Add(btnOpenRoot, 42);

        Add(MakeLabel("关闭窗口时", 10.5f, FontStyle.Bold), 24);
        _radioTray = new RadioButton { Text = "隐藏到系统托盘（组件继续运行）", AutoSize = true, Checked = _settings.CloseToTray, Font = UiFont() };
        _radioExit = new RadioButton { Text = "直接退出程序（组件继续运行）", AutoSize = true, Font = UiFont() };
        Add(_radioTray, 26);
        Add(_radioExit, 36);

        Add(MakeLabel("绿色边界：根目录外状态", 10.5f, FontStyle.Bold), 24);
        _settingsInfo = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Width = 760,
            Height = 190,
            Font = UiFont(8.5f),
        };
        Add(_settingsInfo, 200);
        Add(MakeLabel("说明：本程序不写注册表、不安装服务、不设开机自启；删除根目录即卸载。", 8.5f), 24);
    }

    private void BuildTray()
    {
        _tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "DB Dev Center",
            Visible = true,
        };
        var menu = new ContextMenuStrip();
        var showItem = new ToolStripMenuItem("显示面板");
        showItem.Click += (_, _) => ShowFromExternalLaunch();
        var startItem = new ToolStripMenuItem("启动全部");
        startItem.Click += async (_, _) => await RunStartAllAsync();
        var stopItem = new ToolStripMenuItem("停止全部");
        stopItem.Click += async (_, _) => await RunStopAllAsync();
        var exitItem = new ToolStripMenuItem("退出程序");
        exitItem.Click += (_, _) => ExitProgram();
        menu.Items.AddRange([showItem, startItem, stopItem, new ToolStripSeparator(), exitItem]);
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowFromExternalLaunch();
        _tray.BalloonTipTitle = "DB Dev Center";
        _tray.BalloonTipText = "面板已隐藏到托盘，组件继续运行。双击图标恢复面板。";
    }

    // ---------------------------------------------------------------- 生命周期

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (_startupChecked) return;
        _startupChecked = true;
        if (_selectedId is null || Descriptors.ById(_selectedId) is null)
        {
            // 默认选中第一个已安装组件，右侧详情不至于一片空白。
            _selectedId = Descriptors.Services.FirstOrDefault(s => File.Exists(s.ExePath(_engine.Root)))?.Id
                          ?? Descriptors.Services[0].Id;
        }
        RefreshSettingsPage();
        RebuildResourceRows();
        RefreshUi(engineRefresh: true);
        _timer.Start();
        CheckPathPlanOnStartup();
        CheckConstraintsOnStartup();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && _settings.CloseToTray)
        {
            e.Cancel = true;
            CaptureSettings();
            Hide();
            if (!_settings.FirstRunHintShown)
            {
                _settings.FirstRunHintShown = true;
                _settings.Save(_engine.Root);
                try { _tray?.ShowBalloonTip(3000); } catch { }
            }
            return;
        }
        CaptureSettings();
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        _timer.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }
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
        _exiting = true;
        CaptureSettings();
        Close();
    }

    private void CaptureSettings()
    {
        _settings.CloseToTray = _radioTray?.Checked ?? _settings.CloseToTray;
        _settings.SelectedTab = _tabs?.SelectedIndex ?? 0;
        _settings.SelectedComponent = _selectedId;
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
        if (_settings.WindowWidth is > 400 && _settings.WindowHeight is > 300)
        {
            var rect = new Rectangle(_settings.WindowX ?? 100, _settings.WindowY ?? 100,
                _settings.WindowWidth.Value, _settings.WindowHeight.Value);
            var screen = Screen.FromRectangle(rect).WorkingArea;
            if (screen.IntersectsWith(rect))
            {
                // 钳制到可见工作区：显示器变矮/任务栏变化时不把标题栏或底栏裁到屏幕外。
                rect.Width = Math.Min(rect.Width, screen.Width);
                rect.Height = Math.Min(rect.Height, screen.Height);
                rect.X = Math.Clamp(rect.X, screen.Left, screen.Right - rect.Width);
                rect.Y = Math.Clamp(rect.Y, screen.Top, screen.Bottom - rect.Height);
                StartPosition = FormStartPosition.Manual;
                Bounds = rect;
            }
        }
        if (_settings.SelectedTab is >= 0 and <= 2) _tabs.SelectedIndex = _settings.SelectedTab;
    }

    // ---------------------------------------------------------------- 启动检查

    private void CheckConstraintsOnStartup()
    {
        var constraints = _engine.RootManager.CheckConstraints();
        RefreshSettingsPage();
        if (constraints.Errors.Count > 0)
        {
            _engine.ReadOnly = true;
            Dialogs.Error(this, "根目录不可用",
                string.Join("\r\n", constraints.Errors) + "\r\n\r\n程序进入只读模式：无法安装、保存配置或启停。请把程序放到可写目录后重新启动。");
            RefreshUi(engineRefresh: true);
        }
    }

    private void CheckPathPlanOnStartup()
    {
        _engine.RefreshPathPlan();
        UpdatePathWarnLabel();
        if (_engine.PathPlan.Count == 0 && !_engine.RootMoved) return;

        var lines = _engine.PathPlan.Select(p =>
            $"{p.FileRel} 第 {Math.Max(1, p.LineIndex + 1)} 行 {p.ConfigKey}\r\n  {p.OldValue}  ->  {p.NewValue}").ToList();
        var detail = lines.Count > 0
            ? $"以下 {lines.Count} 项路径配置仍指向旧位置，确认后将重写（只改这些行）：\r\n\r\n" + string.Join("\r\n", lines)
            : $"根路径快照 {_engine.State.RootPath} 与当前目录 {_engine.Root.RootPath} 不一致，确认后将更新快照并清理过时运行态文件（无配置项需要改写）。";
        var choice = Dialogs.Choose(this, "检测到运行时目录已移动",
            detail + "\r\n\r\n选择只读模式将暂时禁止启停、安装与保存配置。",
            ["修复路径（推荐）", "进入只读模式"]);

        if (choice is not null && choice.StartsWith("修复"))
        {
            try
            {
                _engine.ApplyPathRepair();
                Dialogs.Info(this, "路径修复完成", "路径配置已更新，陈旧的 PID 与临时启动脚本已清理。");
            }
            catch (Exception ex)
            {
                _engine.ReadOnly = true;
                Dialogs.Error(this, "路径修复失败", ex.Message + "\r\n\r\n程序进入只读模式。");
            }
        }
        else
        {
            _engine.ReadOnly = true;
        }
        UpdatePathWarnLabel();
        RefreshUi(engineRefresh: true);
        UpdateDetail();
    }

    private void UpdatePathWarnLabel()
    {
        _pathWarnLabel.Text = _engine.ReadOnly
            ? "只读模式（路径待修复）"
            : _engine.PathPlan.Count > 0 || _engine.RootMoved ? "路径待修复" : "";
    }

    private void RefreshSettingsPage()
    {
        var constraints = _engine.RootManager.CheckConstraints();
        var sb = new System.Text.StringBuilder();
        if (constraints.Errors.Count > 0) sb.AppendLine("根目录约束（错误）：" + string.Join("；", constraints.Errors));
        if (constraints.Warnings.Count > 0) sb.AppendLine("根目录约束（警告）：" + string.Join("；", constraints.Warnings));
        if (constraints.Errors.Count == 0 && constraints.Warnings.Count == 0) sb.AppendLine("根目录约束：正常（可写、路径长度可接受）。");
        sb.AppendLine();
        foreach (var note in RootManager.ExternalStateNotes(_engine.Root)) sb.AppendLine(note);
        sb.AppendLine();
        sb.AppendLine($"组件清单：{Catalog.CatalogFile(_engine.Root)}（条目 {_engine.Catalog.Components.Count}）");
        if (_engine.CatalogError is not null) sb.AppendLine($"清单加载错误（已回退内置默认清单）：{_engine.CatalogError}");
        sb.AppendLine($"Erlang cookie（尝试收敛位置）：{_engine.Supervisor.ErlangCookieFile}");
        sb.AppendLine($"Cookie 文件存在：{File.Exists(_engine.Supervisor.ErlangCookieFile)}");
        if (_engine.State.IsCorrupt) sb.AppendLine($"state.json 损坏已重建登记：{_engine.State.CorruptReason}");
        sb.AppendLine($"状态文件：{AppState.StateFile(_engine.Root)}");
        sb.AppendLine($"程序日志：{Path.Combine(_engine.Root.LogsDir, "devcenter")}（2MB 轮转）");
        if (_settingsInfo is not null) _settingsInfo.Text = sb.ToString();
    }

    // ---------------------------------------------------------------- 刷新

    private async void OnTimerTick(object? sender, EventArgs e)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            await Task.Run(() => _engine.Supervisor.Refresh());
            RefreshUi(engineRefresh: false);
        }
        catch { }
        finally { _refreshing = false; }
    }

    private void RefreshUi(bool engineRefresh)
    {
        if (engineRefresh)
        {
            try { _engine.Supervisor.Refresh(); } catch { }
        }
        var snapshots = _engine.Supervisor.Refresh();
        _snapshots = snapshots.ToArray();
        foreach (var snap in _snapshots)
        {
            if (!_rows.TryGetValue(snap.Id, out var row)) continue;
            var d = Descriptors.ById(snap.Id)!;
            row.Name.Text = $"{snap.Name}{(snap.Version is not null ? $" {snap.Version}" : "")}";
            row.Meta.Text = $"{d.Description} · {_engine.PortsText(d)}" +
                            (snap.Pid is not null ? $" · PID {snap.Pid}" : "");
            OperationProgress? op = null;
            var hasOp = _opProgress.TryGetValue(snap.Id, out var foundOp);
            if (hasOp) op = foundOp;
            var busy = snap.IsBusy || hasOp;
            row.Status.Text = busy && op is not null ? op.Message : snap.Message;
            row.Status.ForeColor = snap.Runtime switch
            {
                RuntimeState.Running => Color.FromArgb(30, 140, 70),
                RuntimeState.PortConflict => Color.FromArgb(205, 55, 55),
                RuntimeState.Starting or RuntimeState.Stopping => Color.FromArgb(196, 130, 20),
                _ => Color.Gray,
            };
            row.Progress.Visible = busy;
            if (busy && op is not null)
            {
                if (op.Percent >= 0)
                {
                    row.Progress.Style = ProgressBarStyle.Continuous;
                    row.Progress.Value = Math.Clamp((int)Math.Round(op.Percent), 0, 100);
                }
                else row.Progress.Style = ProgressBarStyle.Marquee;
            }
            // 主按钮
            if (snap.IsBusy)
            {
                row.Main.Text = "取消";
                row.Main.Enabled = true;
            }
            else if (snap.Install == InstallState.NotInstalled || snap.Install == InstallState.Missing)
            {
                row.Main.Text = "安装";
                row.Main.Enabled = !_engine.ReadOnly;
            }
            else if (snap.Runtime == RuntimeState.PortConflict)
            {
                row.Main.Text = "冲突";
                row.Main.Enabled = false;
            }
            else if (snap.Install == InstallState.NeedsRepair)
            {
                row.Main.Text = "修复";
                row.Main.Enabled = !_engine.ReadOnly;
            }
            else if (snap.Runtime == RuntimeState.Running)
            {
                row.Main.Text = "停止";
                row.Main.Enabled = true; // 停止不受只读模式限制
            }
            else
            {
                row.Main.Text = "启动";
                row.Main.Enabled = !_engine.ReadOnly;
            }
            row.Panel.BackColor = string.Equals(_selectedId, snap.Id, StringComparison.OrdinalIgnoreCase)
                ? SystemColors.ControlLightLight
                : SystemColors.Control;
        }

        var running = _snapshots.Count(s => s.Runtime == RuntimeState.Running);
        var totalMem = _snapshots.Where(s => s.Runtime == RuntimeState.Running).Sum(s => s.MemoryMB ?? 0);
        _totalLabel.Text = $"运行中 {running}/{_snapshots.Length} · 合计内存 {totalMem:N0} MB · 预计空闲 ~{_engine.EstimateIdleMB():N0} MB";
        if (_tray is not null) _tray.Text = $"DB Dev Center（运行中 {running}/{_snapshots.Length}）";
        UpdateDetail();
    }

    private ComponentSnapshot? SelectedSnapshot() =>
        _snapshots.FirstOrDefault(s => string.Equals(s.Id, _selectedId, StringComparison.OrdinalIgnoreCase));

    private void UpdateDetail()
    {
        var snap = SelectedSnapshot();
        if (snap is null)
        {
            _detailTitle.Text = "未选择组件";
            _detailState.Text = "";
            foreach (var b in new[] { _btnStart, _btnStop, _btnRestart, _btnInstall, _btnLocalInstall, _btnRepair, _btnRemove })
                b!.Enabled = false;
            return;
        }
        var d = Descriptors.ById(snap.Id)!;
        _detailTitle.Text = $"{snap.Name}{(snap.Version is not null ? $" {snap.Version}" : "")}";
        var busyText = _opProgress.TryGetValue(snap.Id, out var op) ? op.Message : snap.Message;
        _detailState.Text = busyText +
            (snap.Install == InstallState.NeedsRepair ? " · 已安装但未通过验证" : "") +
            (snap.Install == InstallState.VersionUnknown ? " · 版本未知" : "") +
            (_engine.ReadOnly ? " · 只读模式" : "");
        _detailConnection.Text = _engine.ConnectionInfo(d);
        _detailPaths.Text = $"数据：{d.DataPath(_engine.Root)}\r\n日志：{d.MainLogPath(_engine.Root)}";
        _detailConnection.BackColor = SystemColors.Control;
        _detailPaths.ForeColor = Color.Gray;

        var busy = snap.IsBusy;
        var ro = _engine.ReadOnly;
        _btnStart.Enabled = !ro && !busy && snap.Install == InstallState.Installed && snap.Runtime == RuntimeState.Stopped;
        // 停止始终允许：路径待修复时用户需要先停组件，才能执行修复。
        _btnStop.Enabled = !busy && snap.Runtime == RuntimeState.Running;
        _btnRestart.Enabled = !ro && !busy && snap.Runtime == RuntimeState.Running;
        _btnInstall.Enabled = !ro && !busy && (snap.Install == InstallState.NotInstalled || snap.Install == InstallState.Missing);
        _btnLocalInstall.Enabled = _btnInstall.Enabled;
        _btnRepair.Enabled = !ro && !busy && snap.Install is InstallState.Installed or InstallState.NeedsRepair or InstallState.VersionUnknown;
        _btnRemove.Enabled = !ro && !busy && snap.Install != InstallState.NotInstalled;
    }

    // ---------------------------------------------------------------- 操作

    private Progress<OperationProgress> MakeProgress() => new(p =>
    {
        _opProgress[p.ComponentId] = p;
        if (p.Stage is "running" or "stopped" or "failed") _opProgress.Remove(p.ComponentId);
        RefreshUi(engineRefresh: false);
    });

    private async Task OnRowMainButtonAsync(string id)
    {
        _selectedId = id;
        var snap = _engine.Supervisor.SnapshotOf(id);
        if (snap.IsBusy)
        {
            _engine.Supervisor.Cancel(id);
            return;
        }
        try
        {
            switch (snap.Install)
            {
                case InstallState.NotInstalled:
                case InstallState.Missing:
                    await RunInstallAsync(id, local: false);
                    return;
                case InstallState.NeedsRepair:
                    await RunInstallAsync(id, local: false, repair: true);
                    return;
            }
            if (snap.Runtime == RuntimeState.Running)
                await RunLifecycleAsync(id, "stop");
            else if (snap.Runtime == RuntimeState.Stopped && snap.Install == InstallState.Installed)
                await RunLifecycleAsync(id, "start");
            else if (snap.Runtime == RuntimeState.PortConflict)
                Dialogs.Error(this, "端口冲突", snap.Message);
        }
        catch (Exception ex) { ShowOpError(id, ex); }
    }

    private async Task RunForSelectedAsync(string action)
    {
        if (_selectedId is null) return;
        await RunLifecycleAsync(_selectedId, action);
    }

    private async Task RunLifecycleAsync(string id, string action)
    {
        var progress = MakeProgress();
        try
        {
            switch (action)
            {
                case "start": await _engine.Supervisor.StartAsync(id, progress); break;
                case "stop": await _engine.Supervisor.StopAsync(id, progress); break;
                case "restart": await _engine.Supervisor.RestartAsync(id, progress); break;
            }
            RefreshUi(engineRefresh: true);
        }
        catch (Exception ex) { ShowOpError(id, ex); }
        finally { _opProgress.Remove(id); RefreshUi(engineRefresh: false); }
    }

    private async Task RunStartAllAsync()
    {
        var progress = MakeProgress();
        try
        {
            var results = await _engine.Supervisor.StartAllAsync(progress);
            var ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).Select(r => $"{r.Id}：{r.Message}");
            if (failed.Any())
                Dialogs.Warning(this, "全部启动完成（部分失败）", $"成功 {ok}/{results.Count}。\r\n" + string.Join("\r\n", failed));
        }
        catch (Exception ex) { Dialogs.Error(this, "全部启动失败", ex.Message); }
        finally { RefreshUi(engineRefresh: true); }
    }

    private async Task RunStopAllAsync()
    {
        var progress = MakeProgress();
        try
        {
            var results = await _engine.Supervisor.StopAllAsync(progress);
            var stillRunning = _engine.Supervisor.Refresh().Count(s => s.Runtime == RuntimeState.Running);
            var failed = results.Where(r => !r.Ok).Select(r => $"{r.Id}：{r.Message}");
            if (failed.Any() || stillRunning > 0)
                Dialogs.Warning(this, "全部停止未完全完成", $"仍在运行 {stillRunning} 个。\r\n" + string.Join("\r\n", failed));
        }
        catch (Exception ex) { Dialogs.Error(this, "全部停止失败", ex.Message); }
        finally { RefreshUi(engineRefresh: true); }
    }

    private async Task RunInstallAsync(bool local, bool repair = false) =>
        await RunInstallAsync(_selectedId ?? "", local, repair);

    private async Task RunInstallAsync(string id, bool local, bool repair = false)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        string? localPath = null;
        if (local)
        {
            using var ofd = new OpenFileDialog
            {
                Title = "选择本地组件压缩包",
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
            };
            foreach (var f in new[] { _engine.Root.DownloadsDir, _engine.Root.RootPath })
                if (Directory.Exists(f)) { ofd.InitialDirectory = f; break; }
            if (ofd.ShowDialog(this) != DialogResult.OK) return;
            localPath = ofd.FileName;
        }

        var descriptor = Descriptors.ById(id)!;
        // 已存在但未接管的目录先给接管/修复选择。
        if (!repair && File.Exists(descriptor.ExePath(_engine.Root)))
        {
            var choice = Dialogs.Choose(this, "组件已存在",
                $"{descriptor.Name} 已安装在运行时目录中。直接安装会被拒绝；请选择接管（仅登记，不改文件）或修复重装。",
                ["接管现有安装", "修复/重装", "取消"]);
            if (choice is null || choice == "取消") return;
            if (choice.StartsWith("接管"))
            {
                _engine.ScanAdoption();
                RefreshUi(engineRefresh: true);
                return;
            }
            repair = true;
        }

        var progress = MakeProgress();
        try
        {
            var result = await _engine.Provisioner.InstallAsync(id, new InstallOptions(localPath, repair), progress);
            _engine.RegisterResult(id, result);
            Dialogs.Info(this, "安装完成", $"{descriptor.Name} {result.Version} 已安装并通过验证。");
        }
        catch (ProvisionException ex) when (ex.Partial is not null)
        {
            _engine.RegisterResult(id, ex.Partial);
            ShowDiag(id, ex.Message);
            Dialogs.Warning(this, "已安装但未通过验证", ex.Message + "\r\n\r\n可点击“修复”重试，或查看日志诊断。");
        }
        catch (Exception ex) { ShowOpError(id, ex); }
        finally
        {
            _opProgress.Remove(id);
            RebuildResourceRows();
            RefreshUi(engineRefresh: true);
        }
    }

    private async Task RunRemoveAsync()
    {
        if (_selectedId is null) return;
        var id = _selectedId;
        var d = Descriptors.ById(id)!;
        var options = ShowRemoveDialog(d);
        if (options is null) return;
        var (deleteData, deleteLogs) = options.Value;
        try
        {
            await _engine.Provisioner.RemoveAsync(id, deleteData, deleteLogs);
            _engine.Unregister(id);
            _engine.ScanAdoption();
            Dialogs.Info(this, "移除完成",
                $"{d.Name} 程序已移除。" + (deleteData ? "" : $"\r\n数据已保留：{d.DataPath(_engine.Root)}"));
        }
        catch (Exception ex) { ShowOpError(id, ex); }
        finally
        {
            RebuildResourceRows();
            RefreshUi(engineRefresh: true);
        }
    }

    private (bool DeleteData, bool DeleteLogs)? ShowRemoveDialog(ComponentDescriptor d)
    {
        using var form = new Form
        {
            Text = $"移除 {d.Name}",
            Size = new Size(500, 230),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
        };
        var tip = new Label { Text = "默认只移除程序目录，数据和日志保留。\r\n如需同时删除数据，请输入组件名后确认（防误点）。", Location = new Point(14, 12), AutoSize = true };
        var inputLabel = new Label { Text = $"输入组件名 {d.Id} 并勾选删数据（留空则保留数据）：", Location = new Point(14, 62), AutoSize = true };
        var input = new TextBox { Location = new Point(14, 88), Width = 440 };
        var dataChk = new CheckBox { Text = "同时删除数据目录", Location = new Point(14, 118), AutoSize = true };
        var logChk = new CheckBox { Text = "同时删除日志", Location = new Point(200, 118), AutoSize = true };
        var ok = new Button { Text = "确定移除", Location = new Point(300, 152), Width = 90, Height = 30 };
        var cancel = new Button { Text = "取消", Location = new Point(398, 152), Width = 70, Height = 30, DialogResult = DialogResult.Cancel };
        (bool DeleteData, bool DeleteLogs)? area = null;
        ok.Click += (_, _) =>
        {
            if (dataChk.Checked && !string.Equals(input.Text.Trim(), d.Id, StringComparison.OrdinalIgnoreCase))
            {
                Dialogs.Warning(form, "确认信息不匹配", $"请输入组件名 {d.Id} 才能删除数据，或取消勾选保留数据。");
                return;
            }
            area = (dataChk.Checked, logChk.Checked);
            form.DialogResult = DialogResult.OK;
            form.Close();
        };
        form.Controls.AddRange([tip, inputLabel, input, dataChk, logChk, ok, cancel]);
        form.CancelButton = cancel;
        if (form.ShowDialog(this) == DialogResult.OK) return area;
        return null;
    }

    private void ShowOpError(string id, Exception ex)
    {
        var d = Descriptors.ById(id);
        var tail = d is null ? "" : _engine.Supervisor.LogTail(d);
        ShowDiag(id, ex.Message + (tail.Length > 0 ? "\r\n\r\n最近日志：\r\n" + tail : ""));
        Dialogs.Error(this, "操作失败", ex.Message +
            (d is null ? "" : $"\r\n\r\n日志位置：{d.MainLogPath(_engine.Root)}"));
        _engine.Log.Warn($"操作失败 {id}：{ex.Message}");
    }

    private void ShowDiag(string id, string text)
    {
        if (string.Equals(_selectedId, id, StringComparison.OrdinalIgnoreCase))
            _detailDiag.Text = text;
    }

    // ---------------------------------------------------------------- 资源页

    private void RefreshResources()
    {
        _engine.Config.Reload();
        _baseline.Clear();
        foreach (var (keyId, raw) in _engine.Config.SnapshotRaw()) _baseline[keyId] = raw;
        foreach (var (keyId, ui) in _resources)
        {
            var def = ui.Def;
            if (!_baseline.TryGetValue(keyId, out var raw)) continue;
            var (num, option) = def.Decode(raw);
            if (ui.Num is not null && num is not null)
            {
                var v = (decimal)Math.Clamp(num.Value, def.Min, def.Max);
                if (ui.Num.Value != v) ui.Num.Value = v;
            }
            if (ui.Combo is not null && option is not null) ui.Combo.SelectedItem = option;
        }
        UpdateEstimate();
    }

    private void ApplyPreset(int level)
    {
        foreach (var (keyId, ui) in _resources)
        {
            var def = ui.Def;
            if (def.Kind == "Enum")
            {
                if (keyId == "mysql.performance_schema")
                    ui.Combo!.SelectedItem = level == 2 ? "ON" : "OFF";
                continue;
            }
            if (!def.IsMemory || ui.Num is null) continue;
            if (Descriptors.Presets.TryGetValue(keyId, out var p))
            {
                var value = level switch { 0 => p.Low, 1 => p.Default, _ => p.Perf };
                ui.Num.Value = (decimal)Math.Clamp(value, def.Min, def.Max);
            }
        }
        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        if (_estimateLabel is null) return;
        long total = 0;
        foreach (var ui in _resources.Values.Where(r => r.Def.IsMemory && r.Num is not null))
            total += (long)Math.Round(ui.Def.EstimateBaseline + (double)ui.Num!.Value * ui.Def.EstimateFactor);
        var machine = AppEngine.MachineMemoryMB();
        var machineText = machine > 0 ? $"{machine:N0} MB" : "未知";
        var warn = machine > 0 && total > machine / 2 ? "  ⚠ 预计占用超过本机内存 50%，建议降低 ES 堆或 MySQL 缓冲池" : "";
        _estimateLabel.Text = $"预计空闲占用：~{total:N0} MB（经验估算：缓冲池/数据上限/水位/ES 堆比例）  ·  本机内存 {machineText}{warn}";
        _estimateLabel.ForeColor = warn.Length > 0 ? Color.FromArgb(196, 130, 20) : SystemColors.ControlText;
    }

    private List<(string KeyId, double Number, string? Option)> CollectResourceChanges()
    {
        var changes = new List<(string, double, string?)>();
        foreach (var (keyId, ui) in _resources)
        {
            var def = ui.Def;
            if (def.Kind == "Enum")
            {
                var option = ui.Combo?.SelectedItem?.ToString();
                var baseline = _baseline.TryGetValue(keyId, out var raw) ? def.Decode(raw).Option : null;
                if (!string.Equals(option, baseline, StringComparison.OrdinalIgnoreCase) && option is not null)
                    changes.Add((keyId, 0, option));
            }
            else if (ui.Num is not null)
            {
                var num = (double)ui.Num.Value;
                var baselineNum = _baseline.TryGetValue(keyId, out var raw2) ? def.Decode(raw2).Number : null;
                if (baselineNum is null || Math.Abs(num - baselineNum.Value) > 0.001)
                    changes.Add((keyId, num, null));
            }
        }
        return changes;
    }

    private async Task SaveResourcesAsync(bool restart)
    {
        if (_engine.ReadOnly)
        {
            Dialogs.Warning(this, "只读模式", "当前为只读模式（路径待修复），不能保存配置。");
            return;
        }
        var changes = CollectResourceChanges();
        if (changes.Count == 0)
        {
            Dialogs.Info(this, "没有修改", "托管配置值与文件中的当前值一致，无需保存。");
            return;
        }

        // 运行中只保存时提前提示未生效（引擎也会标“需重启”）。
        var affectedRunning = changes
            .Select(c => Descriptors.ManagedKey(c.KeyId)?.ComponentId)
            .Where(id => id is not null && _snapshots.Any(s => s.Id == id && s.Runtime == RuntimeState.Running))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var progress = MakeProgress();
        try
        {
            await _engine.SaveConfigAsync(changes, restart, progress);
            RefreshResources();
            RefreshUi(engineRefresh: true);
            if (!restart && affectedRunning.Count > 0)
            {
                Dialogs.Info(this, "已保存，需重启生效",
                    $"{string.Join("、", affectedRunning)} 正在运行，本次修改已写入配置文件，但需重启后生效。\r\n可再次点击“保存并重启受影响组件”。");
            }
            else
            {
                Dialogs.Info(this, "保存完成", restart ? "配置已保存，受影响组件已重启。" : "配置已保存。");
            }
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "保存失败", ex.Message);
            _engine.Log.Warn($"保存配置失败：{ex.Message}");
        }
    }

    // ---------------------------------------------------------------- 打开目录

    private void OpenComponentLog()
    {
        if (_selectedId is null) return;
        var d = Descriptors.ById(_selectedId)!;
        var main = d.MainLogPath(_engine.Root);
        if (File.Exists(main))
        {
            OpenInExplorer(main, select: true);
            return;
        }
        if (d.LogDirRel is not null)
        {
            var dir = Path.Combine(_engine.Root.RootPath, d.LogDirRel.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(dir)) { OpenInExplorer(dir, select: false); return; }
        }
        Dialogs.Info(this, "日志尚未生成", $"{d.Name} 的日志还不存在：\r\n{main}\r\n组件启动后会生成。");
    }

    private void OpenComponentDataDir()
    {
        if (_selectedId is null) return;
        var d = Descriptors.ById(_selectedId)!;
        var dir = d.DataPath(_engine.Root);
        if (Directory.Exists(dir)) OpenInExplorer(dir, select: false);
        else Dialogs.Info(this, "数据目录不存在", $"{d.Name} 的数据目录尚未创建：\r\n{dir}");
    }

    private void OpenComponentProgramDir()
    {
        if (_selectedId is null) return;
        var d = Descriptors.ById(_selectedId)!;
        var dir = d.DirPath(_engine.Root);
        if (Directory.Exists(dir)) OpenInExplorer(dir, select: false);
        else Dialogs.Info(this, "程序目录不存在", $"{d.Name} 尚未安装：\r\n{dir}");
    }

    private static void OpenInExplorer(string path, bool select)
    {
        try
        {
            var psi = new ProcessStartInfo("explorer.exe", select ? $"/select,\"{path}\"" : $"\"{path}\"")
            {
                UseShellExecute = true,
            };
            Process.Start(psi);
        }
        catch { }
    }
}
