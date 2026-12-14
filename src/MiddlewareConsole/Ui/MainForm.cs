using System.Diagnostics;
using System.Reflection;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Ui;

/// <summary>
/// 主窗体：首页总览 + 每个中间件独立页（连接、配置、日志）+ 设置。
/// 视觉上使用浅灰背景、白色圆角卡片、绿色主操作和自绘标签栏。
/// </summary>
public sealed class MainForm : Form
{
    private readonly AppEngine _engine;
    private readonly UiSettings _settings;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly NavTabs _nav = new();
    private readonly ToolTip _toolTip = new() { AutoPopDelay = 8000 };
    private NotifyIcon? _tray;
    private bool _exiting;
    private bool _refreshing;
    private bool _startupChecked;
    private bool _provisioning;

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

    public MainForm(AppEngine engine)
    {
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
            Invalidate(true);
            Update();
        }
    }

    // ================================================================ 布局骨架

    private void BuildUi()
    {
        Text = "中间件管理";
        ClientSize = new Size(1180, 760);
        MinimumSize = new Size(1040, 660);
        BackColor = Theme.Background;
        Font = Theme.Body;
        AutoScaleMode = AutoScaleMode.Dpi;
        Icon = AppIcon.Load(32);

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.Background,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        Controls.Add(root);
        root.Controls.Add(_nav, 0, 0);
        root.Controls.Add(BuildStatusBar(), 0, 1);

        _nav.AddPage("首页", BuildHomePage());
        foreach (var d in Descriptors.Services)
            _nav.AddPage(d.Name, BuildComponentPage(d));
        _nav.AddPage("设置", BuildSettingsPage());
        _nav.SelectedIndexChanged += (_, _) => OnNavChanged();

        BuildTray();
    }

    private Panel BuildStatusBar()
    {
        var bar = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, bar.Width, 0);
        };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(24, 0, 24, 0),
            BackColor = Theme.Card,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 520));
        _statusMessage = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = Theme.Small,
            ForeColor = Theme.Muted,
            Text = "就绪",
            BackColor = Theme.Card,
        };
        _globalSummary = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            Font = Theme.Small,
            ForeColor = Theme.Muted,
            Text = "运行中 0/4 · 合计工作集 0 MB",
            BackColor = Theme.Card,
        };
        _toolTip.SetToolTip(_globalSummary, "合计工作集是各组件自身所有进程（含 ES 启动器 JVM、MySQL 父子进程等）当前的实际内存占用，启动后会随预热从几十 MB 上升到稳态；预计空闲按托管配置估算。");
        grid.Controls.Add(_statusMessage, 0, 0);
        grid.Controls.Add(_globalSummary, 1, 0);
        bar.Controls.Add(grid);
        return bar;
    }

    private static Panel NewPage() => new()
    {
        Dock = DockStyle.Fill,
        BackColor = Theme.Background,
        AutoScroll = true,
        Padding = new Padding(Theme.PagePadding, 20, Theme.PagePadding, 24),
    };

    private static TableLayoutPanel NewStack()
    {
        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            RowCount = 0,
            BackColor = Theme.Background,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return stack;
    }

    private static void AddCard(TableLayoutPanel stack, Control card)
    {
        card.Dock = DockStyle.Top;
        card.Margin = new Padding(0, 0, 0, Theme.CardGap);
        var row = stack.RowCount;
        stack.RowCount = row + 1;
        stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        stack.Controls.Add(card, 0, row);
    }

    private static Label Label(string text, Font font, Color? color = null) => new()
    {
        Text = text,
        Font = font,
        ForeColor = color ?? Theme.Text,
        AutoSize = true,
        BackColor = Color.Transparent,
    };

    private static Label FixedLabel(string text, Font font, Color color, int width) => new()
    {
        Text = text,
        Font = font,
        ForeColor = color,
        AutoSize = false,
        Width = width,
        Height = 20,
        AutoEllipsis = true,
        TextAlign = ContentAlignment.MiddleLeft,
        BackColor = Color.Transparent,
    };

    private static string FirstLine(string text) =>
        text.Split(["\r\n", "\n"], StringSplitOptions.None)[0];

    private static Color StateColor(ComponentSnapshot snap)
    {
        if (snap.Install is InstallState.NotInstalled or InstallState.Missing) return Theme.GrayDot;
        return snap.Runtime switch
        {
            RuntimeState.Running => Theme.Green,
            RuntimeState.Starting or RuntimeState.Stopping => Theme.Amber,
            RuntimeState.PortConflict or RuntimeState.Failed => Theme.Red,
            _ => Theme.GrayDot,
        };
    }

    private static Color StateTextColor(ComponentSnapshot snap) => StateColor(snap) == Theme.GrayDot
        ? Theme.Muted
        : StateColor(snap);

    // ================================================================ 首页

    private Panel BuildHomePage()
    {
        var page = NewPage();
        var stack = NewStack();
        page.Controls.Add(stack);

        var header = new CardPanel { Dock = DockStyle.Fill, Height = 136 };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.Card,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340));

        var left = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Theme.Card,
        };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        left.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        var title = Label("本地开发环境", Theme.H1);
        title.Dock = DockStyle.Fill;
        title.AutoSize = false;
        title.TextAlign = ContentAlignment.MiddleLeft;
        var subtitle = Label("MySQL · Redis · RabbitMQ · Elasticsearch  |  绿色本地运行时", Theme.Body, Theme.Muted);
        subtitle.Dock = DockStyle.Fill;
        subtitle.AutoSize = false;
        subtitle.AutoEllipsis = true;
        subtitle.TextAlign = ContentAlignment.MiddleLeft;
        var root = Label($"根目录：{_engine.Root.RootPath}", Theme.Small, Theme.Muted);
        root.Dock = DockStyle.Fill;
        root.AutoSize = false;
        root.AutoEllipsis = true;
        root.TextAlign = ContentAlignment.MiddleLeft;
        left.Controls.Add(title, 0, 0);
        left.Controls.Add(subtitle, 0, 1);
        left.Controls.Add(root, 0, 2);

        var right = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.Card,
        };
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        _homeSummary = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleRight,
            Font = Theme.Small,
            ForeColor = Theme.Muted,
            Text = "运行中 0/4",
            BackColor = Theme.Card,
        };
        _toolTip.SetToolTip(_homeSummary, "当前工作集包含组件所有自身进程，启动后会随 JVM/InnoDB/Erlang 预热上升；预计空闲按托管配置估算。");
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Theme.Card,
            Margin = new Padding(0),
        };
        var startAll = new PillButton
        {
            Text = "全部启动",
            Kind = ButtonKind.Primary,
            Width = 104,
            Height = 32,
            Margin = new Padding(6, 0, 0, 0),
        };
        var stopAll = new PillButton
        {
            Text = "全部停止",
            Kind = ButtonKind.Secondary,
            Width = 104,
            Height = 32,
            Margin = new Padding(6, 0, 0, 0),
        };
        startAll.Click += async (_, _) => await RunStartAllAsync();
        stopAll.Click += async (_, _) => await RunStopAllAsync();
        actions.Controls.Add(stopAll);
        actions.Controls.Add(startAll);
        right.Controls.Add(_homeSummary, 0, 0);
        right.Controls.Add(actions, 0, 1);

        grid.Controls.Add(left, 0, 0);
        grid.Controls.Add(right, 1, 0);
        header.Controls.Add(grid);
        AddCard(stack, header);

        foreach (var d in Descriptors.Services)
            AddCard(stack, BuildHomeCard(d));

        return page;
    }

    private CardPanel BuildHomeCard(ComponentDescriptor d)
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Height = 100 };
        var dot = new StatusDot { Location = new Point(18, 26) };
        var name = Label(d.Name, Theme.H2);
        name.Location = new Point(42, 14);
        var desc = Label(d.Description, Theme.Small, Theme.Muted);
        desc.Location = new Point(42, 44);
        var connection = FixedLabel("", Theme.Mono, Theme.Text, 410);
        connection.Location = new Point(330, 14);
        var status = FixedLabel("", Theme.Body, Theme.Muted, 410);
        status.Location = new Point(330, 44);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 230,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.Card,
            Padding = new Padding(0, 28, 0, 0),
        };
        var action = new PillButton
        {
            Text = "启动",
            Kind = ButtonKind.Primary,
            Width = 100,
            Height = 34,
            Margin = new Padding(0, 0, 8, 0),
        };
        var config = new PillButton
        {
            Text = "配置",
            Kind = ButtonKind.Secondary,
            Width = 84,
            Height = 34,
        };
        action.Click += async (_, _) => await OnHomeActionAsync(d.Id);
        config.Click += (_, _) => SelectComponent(d.Id);
        actions.Controls.Add(action);
        actions.Controls.Add(config);

        card.Controls.AddRange([dot, name, desc, connection, status, actions]);
        _homeCards[d.Id] = new HomeCardUi
        {
            Card = card,
            Dot = dot,
            Name = name,
            Connection = connection,
            Status = status,
            Action = action,
            Config = config,
        };
        return card;
    }

    private async Task OnHomeActionAsync(string id)
    {
        if (BlockedByProvisioning()) return;
        var snap = _engine.Supervisor.SnapshotOf(id);
        if (snap.IsBusy)
        {
            _engine.Supervisor.Cancel(id);
            return;
        }
        if (snap.Install is InstallState.NotInstalled or InstallState.Missing)
        {
            SelectComponent(id);
            return;
        }
        if (snap.Runtime == RuntimeState.PortConflict)
        {
            Dialogs.Error(this, "端口冲突", snap.Message);
            return;
        }
        try
        {
            if (snap.Runtime == RuntimeState.Running) await RunLifecycleAsync(id, "stop");
            else await RunLifecycleAsync(id, "start");
        }
        catch { /* RunLifecycle 内部已提示 */ }
    }

    // ================================================================ 组件页

    private Panel BuildComponentPage(ComponentDescriptor d)
    {
        var page = NewPage();
        var stack = NewStack();
        page.Controls.Add(stack);

        var ui = new ComponentPageUi
        {
            Descriptor = d,
            Page = page,
            Dot = new StatusDot { Location = new Point(18, 26) },
            Title = Label(d.Name, Theme.H2),
            State = Label("", Theme.Body, Theme.Muted),
            Connection = new TextBox(),
            Estimate = Label("", Theme.Small, Theme.Muted),
            ConfigRows = new Panel(),
            NotInstalledHint = Label("安装后可以在这里调整内存、策略和端口。", Theme.Body, Theme.Muted),
            Diagnostics = new TextBox(),
            Start = new PillButton { Text = "启动", Kind = ButtonKind.Primary, Dock = DockStyle.Fill, Margin = new Padding(3) },
            Stop = new PillButton { Text = "停止", Kind = ButtonKind.Secondary, Dock = DockStyle.Fill, Margin = new Padding(3) },
            Restart = new PillButton { Text = "重启", Kind = ButtonKind.Secondary, Dock = DockStyle.Fill, Margin = new Padding(3) },
            Install = new PillButton { Text = "安装", Kind = ButtonKind.Secondary, Dock = DockStyle.Fill, Margin = new Padding(3) },
            Repair = new PillButton { Text = "修复", Kind = ButtonKind.Secondary, Dock = DockStyle.Fill, Margin = new Padding(3) },
            Remove = new PillButton { Text = "移除...", Kind = ButtonKind.Danger, Dock = DockStyle.Fill, Margin = new Padding(3) },
            Save = new PillButton { Text = "保存", Kind = ButtonKind.Secondary, Width = 86, Height = 30 },
            SaveRestart = new PillButton { Text = "保存并重启", Kind = ButtonKind.Primary, Width = 120, Height = 30 },
            Copy = new PillButton { Text = "复制", Kind = ButtonKind.Ghost, Width = 64, Height = 28 },
            OpenConfig = new PillButton { Text = "打开配置文件", Kind = ButtonKind.Ghost, Width = 120, Height = 28 },
            RefreshLog = new PillButton { Text = "刷新", Kind = ButtonKind.Ghost, Width = 64, Height = 28 },
        };

        var header = BuildComponentHeader(ui);
        var connection = BuildConnectionCard(ui);
        var config = BuildConfigCard(ui);
        var diagnostics = BuildDiagnosticsCard(ui);
        AddCard(stack, header);
        AddCard(stack, connection);
        AddCard(stack, config);
        AddCard(stack, diagnostics);

        ui.Start.Click += async (_, _) => await RunLifecycleAsync(d.Id, "start");
        ui.Stop.Click += async (_, _) => await RunLifecycleAsync(d.Id, "stop");
        ui.Restart.Click += async (_, _) => await RunLifecycleAsync(d.Id, "restart");
        ui.Install.Click += async (_, _) => await RunInstallChoiceAsync(d.Id);
        ui.Repair.Click += async (_, _) => await RunRepairChoiceAsync(d.Id);
        ui.Remove.Click += async (_, _) => await RunRemoveAsync(d.Id);
        ui.Copy.Click += (_, _) => CopyConnection(d.Id);
        ui.OpenConfig.Click += (_, _) => OpenConfigFile(d);
        ui.RefreshLog.Click += (_, _) => LoadDiagnostics(d.Id);
        ui.Save.Click += async (_, _) => await SaveComponentAsync(d.Id, restart: false);
        ui.SaveRestart.Click += async (_, _) => await SaveComponentAsync(d.Id, restart: true);

        _componentPages[d.Id] = ui;
        return page;
    }

    private CardPanel BuildComponentHeader(ComponentPageUi ui)
    {
        var d = ui.Descriptor;
        var card = new CardPanel { Dock = DockStyle.Fill, Height = 138 };
        ui.Dot.Location = new Point(18, 26);
        ui.Title.Location = new Point(42, 12);
        ui.State.Location = new Point(42, 42);

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 390,
            Height = 102,
            ColumnCount = 3,
            RowCount = 3,
            BackColor = Theme.Card,
        };
        for (var i = 0; i < 3; i++)
        {
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        }

        var log = new PillButton { Text = "日志", Kind = ButtonKind.Ghost, Dock = DockStyle.Fill, Margin = new Padding(3) };
        var data = new PillButton { Text = "数据目录", Kind = ButtonKind.Ghost, Dock = DockStyle.Fill, Margin = new Padding(3) };
        var program = new PillButton { Text = "程序目录", Kind = ButtonKind.Ghost, Dock = DockStyle.Fill, Margin = new Padding(3) };
        log.Click += (_, _) => OpenComponentLog(d.Id);
        data.Click += (_, _) => OpenComponentData(d.Id);
        program.Click += (_, _) => OpenComponentProgram(d.Id);

        grid.Controls.Add(ui.Start, 0, 0);
        grid.Controls.Add(ui.Stop, 1, 0);
        grid.Controls.Add(ui.Restart, 2, 0);
        grid.Controls.Add(ui.Install, 0, 1);
        grid.Controls.Add(ui.Repair, 1, 1);
        grid.Controls.Add(ui.Remove, 2, 1);
        grid.Controls.Add(log, 0, 2);
        grid.Controls.Add(data, 1, 2);
        grid.Controls.Add(program, 2, 2);

        card.Controls.AddRange([ui.Dot, ui.Title, ui.State, grid]);
        return card;
    }

    private CardPanel BuildConnectionCard(ComponentPageUi ui)
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Height = 112 };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.Card,
        };
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var titleRow = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Card };
        var title = Label("连接信息", Theme.H3);
        title.Location = new Point(0, 0);
        ui.Copy.Dock = DockStyle.Right;
        titleRow.Controls.Add(title);
        titleRow.Controls.Add(ui.Copy);

        ui.Connection.Dock = DockStyle.Fill;
        ui.Connection.Multiline = true;
        ui.Connection.ReadOnly = true;
        ui.Connection.BorderStyle = BorderStyle.None;
        ui.Connection.BackColor = Theme.Card;
        ui.Connection.ForeColor = Theme.Text;
        ui.Connection.Font = Theme.Mono;

        grid.Controls.Add(titleRow, 0, 0);
        grid.Controls.Add(ui.Connection, 0, 1);
        card.Controls.Add(grid);
        return card;
    }

    private CardPanel BuildConfigCard(ComponentPageUi ui)
    {
        var d = ui.Descriptor;
        var keys = d.ManagedKeys;
        var card = new CardPanel
        {
            Dock = DockStyle.Fill,
            Height = 30 + keys.Count * 40 + 48 + 36,
        };
        ui.ConfigCard = card;

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            BackColor = Theme.Card,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, keys.Count * 40));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        ui.ConfigGrid = grid;

        var titleRow = new Panel { Dock = DockStyle.Fill, Height = 30, BackColor = Theme.Card };
        var title = Label("配置", Theme.H3);
        title.Location = new Point(0, 0);
        ui.OpenConfig.Dock = DockStyle.Right;
        titleRow.Controls.Add(title);
        titleRow.Controls.Add(ui.OpenConfig);

        ui.NotInstalledHint.Dock = DockStyle.Fill;
        ui.NotInstalledHint.Height = 28;
        ui.NotInstalledHint.Visible = false;

        ui.ConfigRows.Dock = DockStyle.Fill;
        ui.ConfigRows.Height = keys.Count * 40;
        ui.ConfigRows.BackColor = Theme.Card;
        var y = 0;
        foreach (var key in keys)
        {
            var label = Label(key.Label, Theme.Body);
            label.Location = new Point(0, y + 4);
            ui.ConfigRows.Controls.Add(label);

            Control editor;
            if (key.Kind == "Enum")
            {
                var combo = new ComboBox
                {
                    Location = new Point(300, y),
                    Width = 170,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Font = Theme.Body,
                    BackColor = Theme.Card,
                };
                combo.Items.AddRange(key.Options!.Cast<object>().ToArray());
                editor = combo;
            }
            else
            {
                var num = new NumericUpDown
                {
                    Location = new Point(300, y),
                    Width = 140,
                    Minimum = (decimal)key.Min,
                    Maximum = (decimal)key.Max,
                    DecimalPlaces = 0,
                    Increment = key.Kind == "HeapMB" ? 256 : key.IsMemory ? 16 : 1,
                    Font = Theme.Body,
                    ThousandsSeparator = false,
                    BackColor = Theme.Card,
                };
                editor = num;
            }
            ui.ConfigRows.Controls.Add(editor);
            _toolTip.SetToolTip(editor, $"{key.ConfigKey}（{key.FileRel}）");
            if (key.UnitLabel.Length > 0)
            {
                var unit = Label(key.UnitLabel, Theme.Small, Theme.Muted);
                unit.Location = new Point(450, y + 4);
                ui.ConfigRows.Controls.Add(unit);
            }
            var note = Label("需重启", Theme.Small, Theme.Muted);
            note.Location = new Point(520, y + 4);
            ui.ConfigRows.Controls.Add(note);
            ui.Inputs[key.Id] = editor;
            y += 40;
        }

        var bottom = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Height = 48,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Theme.Card,
        };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        ui.Estimate.Dock = DockStyle.Fill;
        ui.Estimate.TextAlign = ContentAlignment.MiddleLeft;
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Theme.Card,
        };
        actions.Controls.Add(ui.SaveRestart);
        actions.Controls.Add(ui.Save);
        ui.SaveRestart.Margin = new Padding(6, 0, 0, 0);
        bottom.Controls.Add(ui.Estimate, 0, 0);
        bottom.Controls.Add(actions, 1, 0);
        ui.ConfigBottom = bottom;

        grid.Controls.Add(titleRow, 0, 0);
        grid.Controls.Add(ui.NotInstalledHint, 0, 1);
        grid.Controls.Add(ui.ConfigRows, 0, 2);
        grid.Controls.Add(bottom, 0, 3);
        card.Controls.Add(grid);
        return card;
    }

    private CardPanel BuildDiagnosticsCard(ComponentPageUi ui)
    {
        var card = new CardPanel { Dock = DockStyle.Fill, Height = 220 };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Theme.Card,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var titleRow = new Panel { Dock = DockStyle.Fill, Height = 30, BackColor = Theme.Card };
        var title = Label("日志与诊断", Theme.H3);
        title.Location = new Point(0, 0);
        ui.RefreshLog.Dock = DockStyle.Right;
        titleRow.Controls.Add(title);
        titleRow.Controls.Add(ui.RefreshLog);

        ui.Diagnostics.Dock = DockStyle.Fill;
        ui.Diagnostics.Multiline = true;
        ui.Diagnostics.ReadOnly = true;
        ui.Diagnostics.ScrollBars = ScrollBars.Vertical;
        ui.Diagnostics.Font = Theme.MonoSmall;
        ui.Diagnostics.BackColor = Theme.CardAlt;
        ui.Diagnostics.BorderStyle = BorderStyle.FixedSingle;
        ui.Diagnostics.Text = "组件启动或安装失败时，这里显示最近日志。";

        grid.Controls.Add(titleRow, 0, 0);
        grid.Controls.Add(ui.Diagnostics, 0, 1);
        card.Controls.Add(grid);
        return card;
    }

    // ================================================================ 设置页

    private Panel BuildSettingsPage()
    {
        var page = NewPage();
        var stack = NewStack();
        page.Controls.Add(stack);

        var rootCard = new CardPanel { Dock = DockStyle.Fill, Height = 124 };
        var rootTitle = Label("本地运行时根目录", Theme.H3);
        rootTitle.Location = new Point(0, 0);
        var rootBox = new TextBox
        {
            Text = _engine.Root.RootPath,
            ReadOnly = true,
            Width = 640,
            Font = Theme.Body,
            Location = new Point(0, 30),
            BackColor = Theme.CardAlt,
        };
        var openRoot = new PillButton { Text = "打开根目录", Kind = ButtonKind.Secondary, Width = 110, Height = 30, Location = new Point(0, 62) };
        openRoot.Click += (_, _) => OpenInExplorer(_engine.Root.RootPath, select: false);
        rootCard.Controls.AddRange([rootTitle, rootBox, openRoot]);
        AddCard(stack, rootCard);

        var closeCard = new CardPanel { Dock = DockStyle.Fill, Height = 116 };
        var closeTitle = Label("关闭窗口时", Theme.H3);
        closeTitle.Location = new Point(0, 0);
        _radioTray = new RadioButton
        {
            Text = "隐藏到系统托盘（组件继续运行）",
            AutoSize = true,
            Checked = _settings.CloseToTray,
            Font = Theme.Body,
            Location = new Point(0, 32),
            BackColor = Theme.Card,
        };
        _radioExit = new RadioButton
        {
            Text = "直接退出程序（组件继续运行）",
            AutoSize = true,
            Font = Theme.Body,
            Location = new Point(0, 58),
            BackColor = Theme.Card,
        };
        closeCard.Controls.AddRange([closeTitle, _radioTray, _radioExit]);
        AddCard(stack, closeCard);

        var boundaryCard = new CardPanel { Dock = DockStyle.Fill, Height = 250 };
        var boundaryTitle = Label("绿色边界：根目录外状态", Theme.H3);
        boundaryTitle.Location = new Point(0, 0);
        _settingsInfo = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = Theme.Small,
            Location = new Point(0, 30),
            Size = new Size(920, 180),
            BackColor = Theme.CardAlt,
            BorderStyle = BorderStyle.FixedSingle,
        };
        boundaryCard.Controls.AddRange([boundaryTitle, _settingsInfo]);
        AddCard(stack, boundaryCard);

        var aboutCard = new CardPanel { Dock = DockStyle.Fill, Height = 150 };
        var aboutTitle = Label("关于", Theme.H3);
        aboutTitle.Location = new Point(0, 0);
        var version = Label($"中间件管理 {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0"}", Theme.Body);
        version.Location = new Point(0, 32);
        var about = Label(
            $"组件清单：{Catalog.CatalogFile(_engine.Root)}\r\n" +
            $"状态文件：{AppState.StateFile(_engine.Root)}\r\n" +
            $"程序日志：{_engine.Root.ToolLogDir}（2MB 轮转）\r\n" +
            "不写注册表、不安装服务、不设开机自启；删除根目录即卸载。",
            Theme.Small, Theme.Muted);
        about.Location = new Point(0, 58);
        aboutCard.Controls.AddRange([aboutTitle, version, about]);
        AddCard(stack, aboutCard);

        return page;
    }

    // ================================================================ 导航与刷新

    private void OnNavChanged()
    {
        var idx = _nav.SelectedIndex;
        if (idx >= 1 && idx <= Descriptors.Services.Count)
        {
            var d = Descriptors.Services[idx - 1];
            LoadComponentConfig(d.Id, reload: true);
            LoadDiagnostics(d.Id);
        }
        else if (idx == 0)
        {
            RefreshUi();
        }
        else if (idx == Descriptors.Services.Count + 1)
        {
            RefreshSettingsPage();
        }
    }

    private void SelectComponent(string id)
    {
        var index = Descriptors.Services.ToList().FindIndex(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) _nav.SelectedIndex = index + 1;
    }

    private void SafeRefresh()
    {
        if (_refreshing) return;
        _refreshing = true;
        try { RefreshUi(); }
        catch { }
        finally { _refreshing = false; }
    }

    private void RefreshUi()
    {
        _snapshots = _engine.Supervisor.Refresh().ToArray();
        foreach (var snap in _snapshots)
        {
            if (_homeCards.TryGetValue(snap.Id, out var home)) UpdateHomeCard(snap, home);
            if (_componentPages.TryGetValue(snap.Id, out var page)) UpdateComponentPage(snap, page);
        }

        var running = _snapshots.Count(s => s.Runtime == RuntimeState.Running);
        var totalMem = _snapshots.Where(s => s.Runtime == RuntimeState.Running).Sum(s => s.MemoryMB ?? 0);
        var estimate = _engine.EstimateIdleMB();
        var summary = $"运行中 {running}/{_snapshots.Length} · 合计工作集 {totalMem:N0} MB · 预计空闲 ~{estimate:N0} MB";
        if (_homeSummary is not null)
            _homeSummary.Text = $"运行中 {running}/{_snapshots.Length} · {totalMem:N0} MB · 空闲 ~{estimate:N0} MB";
        if (_globalSummary is not null) _globalSummary.Text = summary;
        if (_tray is not null) _tray.Text = $"中间件管理（运行中 {running}/{_snapshots.Length}）";
    }

    private void UpdateHomeCard(ComponentSnapshot snap, HomeCardUi ui)
    {
        var d = Descriptors.ById(snap.Id)!;
        ui.Name.Text = string.IsNullOrWhiteSpace(snap.Version) ? snap.Name : $"{snap.Name} {snap.Version}";
        var fullConnection = _engine.ConnectionInfo(d);
        var firstLine = FirstLine(fullConnection);
        if (ui.Connection.Text != firstLine)
        {
            ui.Connection.Text = firstLine;
            _toolTip.SetToolTip(ui.Connection, fullConnection);
        }
        ui.Status.Text = snap.Message;
        ui.Status.ForeColor = StateTextColor(snap);
        ui.Dot.DotColor = StateColor(snap);

        var installed = snap.Install is not (InstallState.NotInstalled or InstallState.Missing);
        if (snap.IsBusy)
        {
            ui.Action.Text = "取消";
            ui.Action.Kind = ButtonKind.Secondary;
            ui.Action.Enabled = true;
        }
        else if (!installed)
        {
            ui.Action.Text = "安装";
            ui.Action.Kind = ButtonKind.Primary;
            ui.Action.Enabled = !_engine.ReadOnly;
        }
        else if (snap.Runtime == RuntimeState.PortConflict)
        {
            ui.Action.Text = "冲突";
            ui.Action.Kind = ButtonKind.Secondary;
            ui.Action.Enabled = false;
        }
        else if (snap.Runtime == RuntimeState.Running)
        {
            ui.Action.Text = "停止";
            ui.Action.Kind = ButtonKind.Secondary;
            ui.Action.Enabled = true;
        }
        else
        {
            ui.Action.Text = "启动";
            ui.Action.Kind = ButtonKind.Primary;
            ui.Action.Enabled = !_engine.ReadOnly;
        }
        if (_provisioning) ui.Action.Enabled = false;
    }

    private void UpdateComponentPage(ComponentSnapshot snap, ComponentPageUi ui)
    {
        var installed = snap.Install is not (InstallState.NotInstalled or InstallState.Missing);
        ui.Title.Text = string.IsNullOrWhiteSpace(snap.Version) ? snap.Name : $"{snap.Name} {snap.Version}";
        ui.State.Text = snap.Message;
        ui.State.ForeColor = StateTextColor(snap);
        ui.Dot.DotColor = StateColor(snap);
        ui.NotInstalledHint.Visible = !installed;
        ui.ConfigRows.Visible = installed;
        ui.ConfigBottom.Visible = installed;
        var keyRows = ui.Descriptor.ManagedKeys.Count * 40;
        if (ui.ConfigGrid.RowStyles.Count >= 4)
        {
            ui.ConfigGrid.RowStyles[2] = new RowStyle(SizeType.Absolute, installed ? keyRows : 0);
            ui.ConfigGrid.RowStyles[3] = new RowStyle(SizeType.Absolute, installed ? 48 : 0);
        }
        ui.ConfigCard.Height = installed
            ? 30 + keyRows + 48 + 36
            : 30 + 28 + 36;

        var busy = snap.IsBusy;
        var locked = busy || _provisioning;
        var ro = _engine.ReadOnly;
        ui.Start.Enabled = !ro && !locked && installed && snap.Runtime == RuntimeState.Stopped;
        ui.Stop.Enabled = !locked && snap.Runtime == RuntimeState.Running;
        ui.Restart.Enabled = !ro && !locked && snap.Runtime == RuntimeState.Running;
        ui.Install.Enabled = !ro && !locked && !installed;
        ui.Repair.Enabled = !ro && !locked && installed && snap.Install != InstallState.NotInstalled;
        ui.Remove.Enabled = !ro && !locked && installed;
        ui.Save.Enabled = !ro && !locked && installed;
        ui.SaveRestart.Enabled = !ro && !locked && installed;
        ui.Copy.Enabled = installed;
        ui.OpenConfig.Enabled = installed;
        foreach (var input in ui.Inputs.Values) input.Enabled = !ro && !locked && installed;
        ui.Estimate.Text = installed
            ? $"预计空闲占用 ~{EstimateComponentMB(ui):N0} MB（本机 {AppEngine.MachineMemoryMB():N0} MB）"
            : "未安装";
    }

    private void LoadComponentConfig(string id, bool reload)
    {
        if (!_componentPages.TryGetValue(id, out var ui)) return;
        var d = ui.Descriptor;
        var installed = File.Exists(d.ExePath(_engine.Root));
        ui.Connection.Text = _engine.ConnectionInfo(d);
        ui.NotInstalledHint.Visible = !installed;
        ui.ConfigRows.Visible = installed;
        ui.Baseline.Clear();

        if (!installed)
        {
            ui.Estimate.Text = "未安装";
            return;
        }

        if (reload)
        {
            try { _engine.Config.Reload(); } catch { }
        }

        foreach (var key in d.ManagedKeys)
        {
            var raw = _engine.Config.GetRaw(key.Id);
            if (raw is null)
            {
                if (ui.Inputs[key.Id] is NumericUpDown num)
                    num.Value = (decimal)Math.Clamp(Descriptors.Presets.TryGetValue(key.Id, out var p) ? p.Default : key.Min, key.Min, key.Max);
                continue;
            }
            var (number, option) = key.Decode(raw);
            if (ui.Inputs[key.Id] is NumericUpDown numCtrl && number is not null)
                numCtrl.Value = (decimal)Math.Clamp(number.Value, key.Min, key.Max);
            else if (ui.Inputs[key.Id] is ComboBox combo && option is not null)
                combo.SelectedItem = option;
            ui.Baseline[key.Id] = raw;
        }
        ui.Estimate.Text = $"预计空闲占用 ~{EstimateComponentMB(ui):N0} MB（本机 {AppEngine.MachineMemoryMB():N0} MB）";
    }

    private long EstimateComponentMB(ComponentPageUi ui)
    {
        long total = 0;
        foreach (var key in ui.Descriptor.ManagedKeys.Where(k => k.IsMemory))
        {
            var value = 0d;
            if (ui.Inputs.TryGetValue(key.Id, out var control) && control is NumericUpDown num)
                value = (double)num.Value;
            else if (Descriptors.Presets.TryGetValue(key.Id, out var preset))
                value = preset.Default;
            total += (long)Math.Round(key.EstimateBaseline + value * key.EstimateFactor);
        }
        return total;
    }

    private void LoadDiagnostics(string id)
    {
        if (!_componentPages.TryGetValue(id, out var ui)) return;
        var d = ui.Descriptor;
        var installed = File.Exists(d.ExePath(_engine.Root));
        var errors = _engine.Config.ErrorsForComponent(d)
            .Select(kv => $"{kv.Key}: {kv.Value}")
            .ToList();
        var parts = new List<string>();
        if (errors.Count > 0)
            parts.Add("配置错误：\r\n" + string.Join("\r\n", errors));
        if (installed)
            parts.Add((errors.Count > 0 ? "最近日志：\r\n" : "") + _engine.Supervisor.LogTail(d));
        else if (errors.Count == 0)
            parts.Add("组件尚未安装。");
        ui.Diagnostics.Text = string.Join("\r\n\r\n", parts);
    }

    // ================================================================ 操作

    private bool BlockedByProvisioning()
    {
        if (!_provisioning) return false;
        SetStatus("正在执行安装/修复/移除操作，请稍候...", Theme.Amber);
        return true;
    }

    private void SetProvisioning(bool value)
    {
        _provisioning = value;
        RefreshUi();
    }

    private Progress<OperationProgress> MakeProgress() => new(p =>
    {
        SetStatus(p.Message, p.Stage is "running" or "stopped" ? Theme.Green : Theme.Muted);
        RefreshUi();
    });

    private void SetStatus(string text, Color color)
    {
        if (_statusMessage is null) return;
        _statusMessage.Text = text;
        _statusMessage.ForeColor = color;
    }

    private async Task RunLifecycleAsync(string id, string action)
    {
        if (BlockedByProvisioning()) return;
        var progress = MakeProgress();
        try
        {
            SetStatus($"{Descriptors.ById(id)!.Name}：{action}...", Theme.Muted);
            switch (action)
            {
                case "start": await _engine.Supervisor.StartAsync(id, progress); break;
                case "stop": await _engine.Supervisor.StopAsync(id, progress); break;
                case "restart": await _engine.Supervisor.RestartAsync(id, progress); break;
            }
            SetStatus($"{Descriptors.ById(id)!.Name} {action} 完成", Theme.Green);
            RefreshUi();
            LoadDiagnostics(id);
        }
        catch (Exception ex)
        {
            ShowOpError(id, ex);
        }
    }

    private async Task RunStartAllAsync()
    {
        if (BlockedByProvisioning()) return;
        var progress = MakeProgress();
        try
        {
            SetStatus("正在启动全部组件...", Theme.Muted);
            var results = await _engine.Supervisor.StartAllAsync(progress);
            var ok = results.Count(r => r.Ok);
            var failed = results.Where(r => !r.Ok).Select(r => $"{Descriptors.ById(r.Id)?.Name ?? r.Id}：{r.Message}").ToList();
            SetStatus(failed.Count == 0 ? "全部组件已启动" : $"全部启动完成，成功 {ok}/{results.Count}", failed.Count == 0 ? Theme.Green : Theme.Amber);
            if (failed.Count > 0)
                Dialogs.Warning(this, "全部启动完成（部分失败）", $"成功 {ok}/{results.Count}。\r\n" + string.Join("\r\n", failed));
            RefreshUi();
        }
        catch (OperationCanceledException)
        {
            SetStatus("全部启动已取消", Theme.Amber);
            RefreshUi();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "全部启动失败", ex.Message);
        }
    }

    private async Task RunStopAllAsync()
    {
        if (BlockedByProvisioning()) return;
        var progress = MakeProgress();
        try
        {
            SetStatus("正在停止全部组件...", Theme.Muted);
            var results = await _engine.Supervisor.StopAllAsync(progress);
            var stillRunning = _engine.Supervisor.Refresh().Count(s => s.Runtime == RuntimeState.Running);
            var failed = results.Where(r => !r.Ok).Select(r => $"{Descriptors.ById(r.Id)?.Name ?? r.Id}：{r.Message}").ToList();
            SetStatus(stillRunning == 0 ? "全部组件已停止" : $"仍有 {stillRunning} 个组件在运行", stillRunning == 0 ? Theme.Green : Theme.Amber);
            if (failed.Count > 0 || stillRunning > 0)
                Dialogs.Warning(this, "全部停止未完全完成", $"仍在运行 {stillRunning} 个。\r\n" + string.Join("\r\n", failed));
            RefreshUi();
        }
        catch (OperationCanceledException)
        {
            SetStatus("全部停止已取消", Theme.Amber);
            RefreshUi();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "全部停止失败", ex.Message);
        }
    }

    private async Task RunInstallChoiceAsync(string id)
    {
        if (BlockedByProvisioning()) return;
        var d = Descriptors.ById(id)!;
        var choice = Dialogs.Choose(this, $"安装 {d.Name}",
            "可以在线下载并校验，也可以使用本地 zip（断网或已有安装包时）。",
            ["在线安装", "本地 zip 安装", "取消"]);
        if (choice is null || choice == "取消") return;
        await RunInstallAsync(id, local: choice.StartsWith("本地"));
    }

    private async Task RunRepairChoiceAsync(string id)
    {
        if (BlockedByProvisioning()) return;
        var d = Descriptors.ById(id)!;
        var choice = Dialogs.Choose(this, $"修复 {d.Name}",
            "修复会重新落位程序文件并保留数据与配置；可在线下载，也可使用本地 zip。",
            ["在线修复", "本地 zip 修复", "取消"]);
        if (choice is null || choice == "取消") return;
        await RunInstallAsync(id, local: choice.StartsWith("本地"), repair: true);
    }

    private async Task RunInstallAsync(string id, bool local, bool repair = false)
    {
        if (BlockedByProvisioning()) return;
        var d = Descriptors.ById(id)!;
        string? localPath = null;
        if (local)
        {
            using var ofd = new OpenFileDialog
            {
                Title = "选择本地组件压缩包",
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
            };
            if (Directory.Exists(_engine.Root.DownloadsDir)) ofd.InitialDirectory = _engine.Root.DownloadsDir;
            else ofd.InitialDirectory = _engine.Root.RootPath;
            if (ofd.ShowDialog(this) != DialogResult.OK) return;
            localPath = ofd.FileName;
        }

        if (!repair && File.Exists(d.ExePath(_engine.Root)))
        {
            var choice = Dialogs.Choose(this, "组件已存在",
                $"{d.Name} 已安装在运行时目录中。直接安装会被拒绝；请选择接管（仅登记，不改文件）或修复重装。",
                ["接管现有安装", "修复/重装", "取消"]);
            if (choice is null || choice == "取消") return;
            if (choice.StartsWith("接管"))
            {
                _engine.ScanAdoption();
                LoadComponentConfig(id, reload: true);
                LoadDiagnostics(id);
                RefreshUi();
                return;
            }
            repair = true;
        }

        // 安装/修复会替换程序目录，运行中必须先停止，避免文件被占用或数据风险。
        var needStop = _engine.Supervisor.SnapshotOf(id).Runtime == RuntimeState.Running;
        if (needStop)
        {
            var stopChoice = Dialogs.Choose(this, "需要先停止",
                $"{d.Name} 正在运行。安装/修复会替换程序文件，需要先停止组件。",
                ["停止并继续", "取消"]);
            if (stopChoice is null || stopChoice == "取消") return;
        }

        SetProvisioning(true);
        try
        {
            if (needStop)
            {
                try
                {
                    await _engine.Supervisor.StopAsync(id);
                    RefreshUi();
                }
                catch (Exception ex)
                {
                    ShowOpError(id, ex);
                    return;
                }
            }

            var progress = MakeProgress();
            SetStatus($"正在安装 {d.Name}...", Theme.Muted);
            var result = await _engine.Provisioner.InstallAsync(id, new InstallOptions(localPath, repair), progress);
            _engine.RegisterResult(id, result);
            LoadComponentConfig(id, reload: true);
            LoadDiagnostics(id);
            RefreshUi();
            SetStatus($"{d.Name} {result.Version} 安装完成", Theme.Green);
            Dialogs.Info(this, "安装完成", $"{d.Name} {result.Version} 已安装并通过验证。");
        }
        catch (ProvisionException ex) when (ex.Partial is not null)
        {
            _engine.RegisterResult(id, ex.Partial);
            if (_componentPages.TryGetValue(id, out var ui)) ui.Diagnostics.Text = ex.Message;
            RefreshUi();
            Dialogs.Warning(this, "已安装但未通过验证", ex.Message + "\r\n\r\n可点击“修复”重试，或查看日志诊断。");
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{d.Name} 安装操作已取消", Theme.Amber);
            RefreshUi();
        }
        catch (Exception ex)
        {
            ShowOpError(id, ex);
        }
        finally
        {
            SetProvisioning(false);
        }
    }

    private async Task SaveComponentAsync(string id, bool restart)
    {
        if (BlockedByProvisioning()) return;
        if (!_componentPages.TryGetValue(id, out var ui)) return;
        if (_engine.ReadOnly)
        {
            Dialogs.Warning(this, "只读模式", "当前为只读模式（路径待修复），不能保存配置。");
            return;
        }
        var changes = CollectChanges(ui);
        if (changes.Count == 0)
        {
            Dialogs.Info(this, "没有修改", "托管配置值与文件中的当前值一致，无需保存。");
            return;
        }

        var running = _engine.Supervisor.SnapshotOf(id).Runtime == RuntimeState.Running;
        var changesPort = changes.Any(c => Descriptors.ManagedKey(c.KeyId)?.Kind is "Port" or "HostPort");
        if (running && !restart && changesPort)
        {
            Dialogs.Warning(this, "需要重启", $"{ui.Descriptor.Name} 正在运行，修改端口需要重启后生效，请点击“保存并重启”。");
            return;
        }
        var progress = MakeProgress();
        try
        {
            await _engine.SaveConfigAsync(changes, restart, progress);
            LoadComponentConfig(id, reload: true);
            LoadDiagnostics(id);
            RefreshUi();
            if (!restart && running)
            {
                SetStatus("配置已保存，需重启后生效", Theme.Amber);
                Dialogs.Info(this, "已保存，需重启生效",
                    $"{ui.Descriptor.Name} 正在运行，修改已写入配置文件，但需重启后生效。\r\n可再次点击“保存并重启”。");
            }
            else
            {
                SetStatus("配置已保存", Theme.Green);
                Dialogs.Info(this, "保存完成", restart ? "配置已保存，组件已重启。" : "配置已保存。");
            }
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "保存失败", ex.Message);
            ui.Diagnostics.Text = ex.Message;
            SetStatus("保存配置失败", Theme.Red);
        }
    }

    private static List<(string KeyId, double Number, string? Option)> CollectChanges(ComponentPageUi ui)
    {
        var changes = new List<(string, double, string?)>();
        foreach (var key in ui.Descriptor.ManagedKeys)
        {
            if (!ui.Inputs.TryGetValue(key.Id, out var control)) continue;
            ui.Baseline.TryGetValue(key.Id, out var baselineRaw);
            if (key.Kind == "Enum")
            {
                var option = (control as ComboBox)?.SelectedItem?.ToString();
                if (option is null) continue;
                var baseline = baselineRaw is null ? null : key.Decode(baselineRaw).Option;
                if (!string.Equals(option, baseline, StringComparison.OrdinalIgnoreCase))
                    changes.Add((key.Id, 0, option));
            }
            else if (control is NumericUpDown num)
            {
                var value = (double)num.Value;
                var baseline = baselineRaw is null ? (double?)null : key.Decode(baselineRaw).Number;
                if (baseline is null || Math.Abs(value - baseline.Value) > 0.001)
                    changes.Add((key.Id, value, null));
            }
        }
        return changes;
    }

    private async Task RunRemoveAsync(string id)
    {
        if (BlockedByProvisioning()) return;
        var d = Descriptors.ById(id)!;
        var options = ShowRemoveDialog(d);
        if (options is null) return;
        SetProvisioning(true);
        try
        {
            SetStatus($"正在移除 {d.Name}...", Theme.Muted);
            await _engine.Provisioner.RemoveAsync(id, options.Value.DeleteData, options.Value.DeleteLogs);
            _engine.Unregister(id);
            _engine.ScanAdoption();
            LoadComponentConfig(id, reload: true);
            LoadDiagnostics(id);
            RefreshUi();
            SetStatus($"{d.Name} 已移除", Theme.Green);
            Dialogs.Info(this, "移除完成",
                $"{d.Name} 程序已移除。" + (options.Value.DeleteData ? "" : $"\r\n数据已保留：{d.DataPath(_engine.Root)}"));
        }
        catch (OperationCanceledException)
        {
            SetStatus($"{d.Name} 移除已取消", Theme.Amber);
            RefreshUi();
        }
        catch (Exception ex)
        {
            ShowOpError(id, ex);
        }
        finally
        {
            SetProvisioning(false);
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
            BackColor = Theme.Background,
            Font = Theme.Body,
        };
        var tip = Label("默认只移除程序目录，数据和日志保留。\r\n如需同时删除数据，请输入组件名后确认（防误点）。", Theme.Body, Theme.Muted);
        tip.Location = new Point(14, 12);
        var inputLabel = Label($"输入组件名 {d.Id} 并勾选删数据（留空则保留数据）：", Theme.Body);
        inputLabel.Location = new Point(14, 64);
        var input = new TextBox { Location = new Point(14, 90), Width = 440, Font = Theme.Body };
        var dataChk = new CheckBox { Text = "同时删除数据目录", Location = new Point(14, 122), AutoSize = true, BackColor = Theme.Background };
        var logChk = new CheckBox { Text = "同时删除日志", Location = new Point(200, 122), AutoSize = true, BackColor = Theme.Background };
        var ok = new PillButton { Text = "确定移除", Kind = ButtonKind.Danger, Location = new Point(300, 158), Width = 90, Height = 30 };
        var cancel = new PillButton { Text = "取消", Kind = ButtonKind.Secondary, Location = new Point(398, 158), Width = 70, Height = 30 };
        (bool DeleteData, bool DeleteLogs)? result = null;
        ok.Click += (_, _) =>
        {
            if (dataChk.Checked && !string.Equals(input.Text.Trim(), d.Id, StringComparison.OrdinalIgnoreCase))
            {
                Dialogs.Warning(form, "确认信息不匹配", $"请输入组件名 {d.Id} 才能删除数据，或取消勾选保留数据。");
                return;
            }
            result = (dataChk.Checked, logChk.Checked);
            form.DialogResult = DialogResult.OK;
            form.Close();
        };
        cancel.Click += (_, _) => { form.DialogResult = DialogResult.Cancel; form.Close(); };
        form.Controls.AddRange([tip, inputLabel, input, dataChk, logChk, ok, cancel]);
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? result : null;
    }

    private void ShowOpError(string id, Exception ex)
    {
        var d = Descriptors.ById(id);
        var tail = d is null ? "" : _engine.Supervisor.LogTail(d);
        if (_componentPages.TryGetValue(id, out var ui))
            ui.Diagnostics.Text = ex.Message + (tail.Length > 0 ? "\r\n\r\n最近日志：\r\n" + tail : "");
        SetStatus($"{d?.Name ?? id} 操作失败：{ex.Message}", Theme.Red);
        Dialogs.Error(this, "操作失败", ex.Message + (d is null ? "" : $"\r\n\r\n日志位置：{d.MainLogPath(_engine.Root)}"));
        _engine.Log.Warn($"操作失败 {id}：{ex.Message}");
    }

    // ================================================================ 目录与复制

    private void CopyConnection(string id)
    {
        if (!_componentPages.TryGetValue(id, out var ui)) return;
        try
        {
            Clipboard.SetText(ui.Connection.Text);
            SetStatus("连接信息已复制到剪贴板", Theme.Green);
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, "复制失败", ex.Message);
        }
    }

    private void OpenConfigFile(ComponentDescriptor d)
    {
        var key = d.ManagedKeys.FirstOrDefault();
        if (key is null) return;
        var path = Path.Combine(_engine.Root.RootPath, key.FileRel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            Dialogs.Info(this, "配置文件不存在", path);
            return;
        }
        try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = false }); }
        catch (Exception ex) { Dialogs.Error(this, "打开配置失败", ex.Message); }
    }

    private void OpenComponentLog(string id)
    {
        var d = Descriptors.ById(id)!;
        var main = d.MainLogPath(_engine.Root);
        if (File.Exists(main)) { OpenInExplorer(main, select: true); return; }
        if (d.LogDirRel is not null)
        {
            var dir = Path.Combine(_engine.Root.RootPath, d.LogDirRel.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(dir)) { OpenInExplorer(dir, select: false); return; }
        }
        Dialogs.Info(this, "日志尚未生成", $"{d.Name} 的日志还不存在：\r\n{main}\r\n组件启动后会生成。");
    }

    private void OpenComponentData(string id)
    {
        var d = Descriptors.ById(id)!;
        var dir = d.DataPath(_engine.Root);
        if (Directory.Exists(dir)) OpenInExplorer(dir, select: false);
        else Dialogs.Info(this, "数据目录不存在", $"{d.Name} 的数据目录尚未创建：\r\n{dir}");
    }

    private void OpenComponentProgram(string id)
    {
        var d = Descriptors.ById(id)!;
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

    // ================================================================ 设置、托盘、窗口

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
        sb.AppendLine($"Erlang cookie（收敛位置）：{_engine.Supervisor.ErlangCookieFile}");
        if (_engine.Config.HasErrors)
        {
            sb.AppendLine("配置解析/校验错误：");
            foreach (var kv in _engine.Config.Errors)
                sb.AppendLine($"  {kv.Key}: {kv.Value}");
        }
        else
        {
            sb.AppendLine("配置校验：正常。");
        }
        if (_engine.State.SchemaTooNew)
            sb.AppendLine($"state.json 版本过高（schema={_engine.State.Schema}，支持 {AppState.CurrentSchema}）：只读保护，不会覆盖该文件。{_engine.State.CorruptReason}");
        else if (_engine.State.IsCorrupt)
            sb.AppendLine($"state.json 损坏已重建登记：{_engine.State.CorruptReason}");
        if (_settingsInfo is not null) _settingsInfo.Text = sb.ToString();
    }

    private void BuildTray()
    {
        _tray = new NotifyIcon
        {
            Icon = AppIcon.Load(32),
            Text = "中间件管理",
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
        _tray.BalloonTipTitle = "中间件管理";
        _tray.BalloonTipText = "面板已隐藏到托盘，组件继续运行。双击图标恢复面板。";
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
        if (_engine.State.SchemaTooNew)
            CheckStateSchemaOnStartup();
        else
        {
            CheckPathPlanOnStartup();
            CheckConstraintsOnStartup();
        }
        CheckConfigErrorsOnStartup();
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

    private void CheckPathPlanOnStartup()
    {
        _engine.RefreshPathPlan();
        if (_engine.PathPlan.Count == 0 && !_engine.RootMoved) return;

        var lines = _engine.PathPlan.Select(p =>
            $"{p.FileRel} 第 {Math.Max(1, p.LineIndex + 1)} 行 {p.ConfigKey}\r\n  {p.OldValue}  ->  {p.NewValue}").ToList();
        var detail = lines.Count > 0
            ? $"以下 {lines.Count} 项路径配置仍指向旧位置，确认后将重写（只改这些行）：\r\n\r\n" + string.Join("\r\n", lines)
            : $"根路径快照 {_engine.State.RootPath} 与当前目录 {_engine.Root.RootPath} 不一致，确认后将更新快照并清理过时运行态文件。";
        var choice = Dialogs.Choose(this, "检测到运行时目录已移动",
            detail + "\r\n\r\n选择只读模式将暂时禁止启动、安装与保存配置（停止仍可用）。",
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
        RefreshUi();
        foreach (var d in Descriptors.Services) LoadComponentConfig(d.Id, reload: true);
        OnNavChanged();
    }

    private void CheckConstraintsOnStartup()
    {
        var constraints = _engine.RootManager.CheckConstraints();
        if (constraints.Errors.Count > 0)
        {
            _engine.ReadOnly = true;
            Dialogs.Error(this, "根目录不可用",
                string.Join("\r\n", constraints.Errors) + "\r\n\r\n程序进入只读模式：无法安装、保存配置或启动。请把程序放到可写目录后重新启动。");
            RefreshUi();
        }
    }

    private void CheckStateSchemaOnStartup()
    {
        _engine.ReadOnly = true;
        SetStatus("state.json 版本过高，已进入只读模式", Theme.Red);
        Dialogs.Error(this, "状态文件版本过高",
            $"app\\state.json 由更高版本（schema={_engine.State.Schema}）生成，当前程序仅支持 schema={AppState.CurrentSchema}。\r\n\r\n" +
            "为避免覆盖该文件，程序进入只读模式：不能启动、安装、修复、移除或保存配置（停止组件、查看日志仍可用）。");
        RefreshUi();
    }

    private void CheckConfigErrorsOnStartup()
    {
        if (!_engine.Config.HasErrors) return;
        SetStatus("配置存在错误，请查看组件诊断或设置页", Theme.Red);
        var lines = _engine.Config.Errors.Select(kv => $"{kv.Key}: {kv.Value}").ToList();
        Dialogs.Warning(this, "配置存在问题",
            "以下配置项解析失败或值无效，相关组件可能无法启动：\r\n\r\n" + string.Join("\r\n", lines));
    }
}
