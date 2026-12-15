using System.Diagnostics;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Ui;

public sealed partial class MainForm
{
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
        try { using var proc = Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = false }); }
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

    /// <summary>存在则用资源管理器打开，不存在则提示（数据/程序/日志入口共用模式）。</summary>
    private void OpenExistingOrInfo(string path, bool select, bool isDirectory, string missTitle, string missText)
    {
        if (isDirectory ? Directory.Exists(path) : File.Exists(path)) OpenInExplorer(path, select);
        else Dialogs.Info(this, missTitle, missText);
    }

    private void OpenComponentData(string id)
    {
        var d = Descriptors.ById(id)!;
        var dir = d.DataPath(_engine.Root);
        OpenExistingOrInfo(dir, select: false, isDirectory: true, "数据目录不存在",
            $"{d.Name} 的数据目录尚未创建：\r\n{dir}");
    }

    private void OpenComponentProgram(string id)
    {
        var d = Descriptors.ById(id)!;
        var dir = d.DirPath(_engine.Root);
        OpenExistingOrInfo(dir, select: false, isDirectory: true, "程序目录不存在",
            $"{d.Name} 尚未安装：\r\n{dir}");
    }

    private static void OpenInExplorer(string path, bool select)
    {
        try
        {
            var psi = new ProcessStartInfo("explorer.exe", select ? $"/select,\"{path}\"" : $"\"{path}\"")
            {
                UseShellExecute = true,
            };
            // 只释放 Process 包装句柄，不影响已拉起的 explorer 进程本身。
            using var proc = Process.Start(psi);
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
        _trayMenu = menu;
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
