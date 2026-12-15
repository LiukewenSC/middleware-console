using MiddlewareConsole.Core;

namespace MiddlewareConsole.Ui;

public sealed partial class MainForm
{
    // ================================================================ 导航与刷新

    private void OnNavChanged()
    {
        var idx = _nav.SelectedIndex;
        if (idx >= 1 && idx <= Descriptors.Services.Count)
        {
            var d = Descriptors.Services[idx - 1];
            LoadComponentConfig(d.Id, reload: true, preserveUnsaved: true);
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

    private void LoadComponentConfig(string id, bool reload, bool preserveUnsaved = false)
    {
        if (!_componentPages.TryGetValue(id, out var ui)) return;
        var d = ui.Descriptor;
        var installed = File.Exists(d.ExePath(_engine.Root));
        ui.Connection.Text = _engine.ConnectionInfo(d);
        ui.NotInstalledHint.Visible = !installed;
        ui.ConfigRows.Visible = installed;
        // 切页导航时保留未保存编辑：有脏值就只更新连接信息，不覆写输入与基线，避免编辑被静默吞掉。
        if (preserveUnsaved && installed && ui.Baseline.Count > 0 && CollectChanges(ui).Count > 0)
            return;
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
                else if (ui.Inputs[key.Id] is ComboBox combo && key.Options is { Length: > 0 })
                    combo.SelectedItem = key.Options[0]; // 缺键时给可选值，保存能把键写回去（基线保持缺失计为变更）
                else if (ui.Inputs[key.Id] is TextBox tb)
                    tb.Text = ""; // 缺键留空，基线保持缺失，输入后保存即写回
                continue;
            }
            var (number, option) = key.Decode(raw);
            if (ui.Inputs[key.Id] is NumericUpDown numCtrl && number is not null)
                numCtrl.Value = (decimal)Math.Clamp(number.Value, key.Min, key.Max);
            else if (ui.Inputs[key.Id] is ComboBox combo)
                combo.SelectedItem = option ?? (key.Options is { Length: > 0 } ? key.Options[0] : null);
            else if (ui.Inputs[key.Id] is TextBox tbCtrl)
                tbCtrl.Text = option ?? raw;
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
}
