using System.Reflection;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Ui;

public sealed partial class MainForm
{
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
            else if (key.Kind == "Text")
            {
                var tb = new TextBox
                {
                    Location = new Point(300, y),
                    Width = 220,
                    Font = Theme.Body,
                    BackColor = Theme.Card,
                };
                if (key.IsPassword) tb.PasswordChar = '●';
                editor = tb;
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
}
