using MiddlewareConsole.Core;

namespace MiddlewareConsole.Ui;

public sealed partial class MainForm
{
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

    /// <summary>在途操作计数（退出守卫用）：所有生命周期/安装/移除/保存入口经此包裹。</summary>
    private async Task TrackOpAsync(Func<Task> op)
    {
        Interlocked.Increment(ref _inFlightOps);
        try { await op(); }
        finally { Interlocked.Decrement(ref _inFlightOps); }
    }

    /// <summary>窗体隐藏在托盘时对话框不能以不可见窗体为属主，改无属主弹出。</summary>
    private IWin32Window? DialogOwner => Visible ? this : null;

    private DateTime _lastProgressRefresh = DateTime.MinValue;

    private Progress<OperationProgress> MakeProgress() => new(p =>
    {
        SetStatus(p.Message, p.Stage is "running" or "stopped" ? Theme.Green : Theme.Muted);
        // 下载等高频进度下全量 Refresh 会把 UI 线程堵住：最多每秒刷新一次，终态必刷。
        var now = DateTime.UtcNow;
        if (p.Stage is "running" or "stopped" || now - _lastProgressRefresh >= TimeSpan.FromSeconds(1))
        {
            _lastProgressRefresh = now;
            RefreshUi();
        }
    });

    private void SetStatus(string text, Color color)
    {
        if (_statusMessage is null) return;
        _statusMessage.Text = text;
        _statusMessage.ForeColor = color;
    }

    private Task RunLifecycleAsync(string id, string action)
        => TrackOpAsync(() => RunLifecycleCoreAsync(id, action));

    private async Task RunLifecycleCoreAsync(string id, string action)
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
        catch (OperationCanceledException)
        {
            // 用户主动从首页取消的不该弹“操作失败”模态框（与全部启动/安装入口行为一致）。
            SetStatus($"{Descriptors.ById(id)!.Name} 操作已取消", Theme.Amber);
            RefreshUi();
            LoadDiagnostics(id);
        }
        catch (Exception ex)
        {
            ShowOpError(id, ex);
        }
    }

    private Task RunStartAllAsync() => TrackOpAsync(RunStartAllCoreAsync);

    private async Task RunStartAllCoreAsync()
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
                Dialogs.Warning(DialogOwner, "全部启动完成（部分失败）", $"成功 {ok}/{results.Count}。\r\n" + string.Join("\r\n", failed));
            RefreshUi();
        }
        catch (OperationCanceledException)
        {
            SetStatus("全部启动已取消", Theme.Amber);
            RefreshUi();
        }
        catch (Exception ex)
        {
            Dialogs.Error(DialogOwner, "全部启动失败", ex.Message);
        }
    }

    private Task RunStopAllAsync() => TrackOpAsync(RunStopAllCoreAsync);

    private async Task RunStopAllCoreAsync()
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
                Dialogs.Warning(DialogOwner, "全部停止未完全完成", $"仍在运行 {stillRunning} 个。\r\n" + string.Join("\r\n", failed));
            RefreshUi();
        }
        catch (OperationCanceledException)
        {
            SetStatus("全部停止已取消", Theme.Amber);
            RefreshUi();
        }
        catch (Exception ex)
        {
            Dialogs.Error(DialogOwner, "全部停止失败", ex.Message);
        }
    }

    private async Task RunInstallChoiceAsync(string id)
    {
        if (BlockedByProvisioning()) return;
        var d = Descriptors.ById(id)!;
        var choice = Dialogs.Choose(DialogOwner, $"安装 {d.Name}",
            "可以在线下载并校验，也可以使用本地 zip（断网或已有安装包时）。",
            ["在线安装", "本地 zip 安装", "取消"]);
        if (choice is null || choice == "取消") return;
        await RunInstallAsync(id, local: choice.StartsWith("本地"));
    }

    private async Task RunRepairChoiceAsync(string id)
    {
        if (BlockedByProvisioning()) return;
        var d = Descriptors.ById(id)!;
        var choice = Dialogs.Choose(DialogOwner, $"修复 {d.Name}",
            "修复会重新落位程序文件并保留数据与配置；可在线下载，也可使用本地 zip。",
            ["在线修复", "本地 zip 修复", "取消"]);
        if (choice is null || choice == "取消") return;
        await RunInstallAsync(id, local: choice.StartsWith("本地"), repair: true);
    }

    private Task RunInstallAsync(string id, bool local, bool repair = false)
        => TrackOpAsync(() => RunInstallCoreAsync(id, local, repair));

    private async Task RunInstallCoreAsync(string id, bool local, bool repair = false)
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
            var choice = Dialogs.Choose(DialogOwner, "组件已存在",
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
            var stopChoice = Dialogs.Choose(DialogOwner, "需要先停止",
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
            Dialogs.Info(DialogOwner, "安装完成", $"{d.Name} {result.Version} 已安装并通过验证。");
        }
        catch (ProvisionException ex) when (ex.Partial is not null)
        {
            _engine.RegisterResult(id, ex.Partial);
            if (_componentPages.TryGetValue(id, out var ui)) ui.Diagnostics.Text = ex.Message;
            RefreshUi();
            Dialogs.Warning(DialogOwner, "已安装但未通过验证", ex.Message + "\r\n\r\n可点击“修复”重试，或查看日志诊断。");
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

    private Task SaveComponentAsync(string id, bool restart)
        => TrackOpAsync(() => SaveComponentCoreAsync(id, restart));

    private async Task SaveComponentCoreAsync(string id, bool restart)
    {
        if (BlockedByProvisioning()) return;
        if (!_componentPages.TryGetValue(id, out var ui)) return;
        if (_engine.ReadOnly)
        {
            Dialogs.Warning(DialogOwner, "只读模式", "当前为只读模式（路径待修复），不能保存配置。");
            return;
        }
        var changes = CollectChanges(ui);
        if (changes.Count == 0)
        {
            Dialogs.Info(DialogOwner, "没有修改", "托管配置值与文件中的当前值一致，无需保存。");
            return;
        }

        var running = _engine.Supervisor.SnapshotOf(id).Runtime == RuntimeState.Running;
        var changesPort = changes.Any(c => Descriptors.ManagedKey(c.KeyId)?.Kind is "Port" or "HostPort");
        if (running && !restart && changesPort)
        {
            Dialogs.Warning(DialogOwner, "需要重启", $"{ui.Descriptor.Name} 正在运行，修改端口需要重启后生效，请点击“保存并重启”。");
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
                Dialogs.Info(DialogOwner, "已保存，需重启生效",
                    $"{ui.Descriptor.Name} 正在运行，修改已写入配置文件，但需重启后生效。\r\n可再次点击“保存并重启”。");
            }
            else
            {
                SetStatus("配置已保存", Theme.Green);
                Dialogs.Info(DialogOwner, "保存完成", restart ? "配置已保存，组件已重启。" : "配置已保存。");
            }
        }
        catch (OperationCanceledException)
        {
            // 配置可能已经写入、重启被取消：按磁盘现状刷新，明确告诉用户已保存。
            LoadComponentConfig(id, reload: true);
            LoadDiagnostics(id);
            RefreshUi();
            SetStatus("配置已保存，重启已取消", Theme.Amber);
            Dialogs.Warning(DialogOwner, "重启已取消",
                $"{ui.Descriptor.Name} 的配置已保存到文件，但重启已取消，组件可能已停止。请确认状态后手动启动。");
        }
        catch (Exception ex)
        {
            // AppEngine 在“已保存但重启失败”时异常消息会注明“配置已保存”，据此区分提示与文案，
            // 并按磁盘现状刷新基线，避免拿旧基线重复保存。
            LoadComponentConfig(id, reload: true);
            LoadDiagnostics(id);
            RefreshUi();
            var saved = ex.Message.Contains("配置已保存", StringComparison.Ordinal);
            if (saved)
            {
                Dialogs.Warning(DialogOwner, "已保存，但重启失败", ex.Message);
                SetStatus("配置已保存，重启失败", Theme.Amber);
            }
            else
            {
                Dialogs.Error(DialogOwner, "保存失败", ex.Message);
                SetStatus("保存配置失败", Theme.Red);
            }
            ui.Diagnostics.Text = ex.Message;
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
            else if (control is TextBox tb)
            {
                var baseline = baselineRaw is null ? null : key.Decode(baselineRaw).Option;
                if (baseline is null || !string.Equals(tb.Text, baseline, StringComparison.Ordinal))
                    changes.Add((key.Id, 0, tb.Text));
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

    private Task RunRemoveAsync(string id) => TrackOpAsync(() => RunRemoveCoreAsync(id));

    private async Task RunRemoveCoreAsync(string id)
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
            var keptText = options.Value.DeleteData ? "" : $"\r\n数据已保留：{d.DataPath(_engine.Root)}";
            if (d.Id == "nacos" && string.Equals(_engine.Config.GetOption("nacos.storage"), "mysql", StringComparison.OrdinalIgnoreCase))
                keptText += "\r\n外部 MySQL 数据库未删除。";
            Dialogs.Info(DialogOwner, "移除完成",
                $"{d.Name} 程序已移除。" + keptText);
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
        var tipText = "默认只移除程序目录，数据和日志保留。\r\n如需同时删除数据，请输入组件名后确认（防误点）。";
        if (d.Id == "nacos")
        {
            var storage = _engine.Config.GetOption("nacos.storage") ?? "derby";
            tipText = string.Equals(storage, "mysql", StringComparison.OrdinalIgnoreCase)
                ? "默认只移除程序。外部 MySQL 数据库不会被删除。\r\n勾选删数据仅删除本机残留数据目录。"
                : "默认只移除程序，Derby 数据保留。\r\n如需同时删除数据，请输入组件名后确认（防误点）。";
        }
        var tip = Label(tipText, Theme.Body, Theme.Muted);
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
        Dialogs.Error(DialogOwner, "操作失败", ex.Message + (d is null ? "" : $"\r\n\r\n日志位置：{d.MainLogPath(_engine.Root)}"));
        _engine.Log.Warn($"操作失败 {id}：{ex.Message}");
    }
}
