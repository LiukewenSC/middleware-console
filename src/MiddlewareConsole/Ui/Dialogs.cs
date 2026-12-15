namespace MiddlewareConsole.Ui;

/// <summary>原生 TaskDialog 封装（失败回退 MessageBox），保证确认路径可取消。</summary>
public static class Dialogs
{
    public static void Info(IWin32Window? owner, string title, string message) =>
        Show(owner, title, message, TaskDialogIcon.Information);

    public static void Warning(IWin32Window? owner, string title, string message) =>
        Show(owner, title, message, TaskDialogIcon.Warning);

    public static void Error(IWin32Window? owner, string title, string message) =>
        Show(owner, title, message, TaskDialogIcon.Error);

    private static void Show(IWin32Window? owner, string title, string message, TaskDialogIcon icon)
    {
        try
        {
            // TaskDialogPage/Button 不是 IDisposable（原生对话框在 ShowDialog 返回后即销毁，无句柄泄漏），不做 using。
            var page = new TaskDialogPage
            {
                Heading = title,
                Text = message,
                Icon = icon,
            };
            page.Buttons.Add(new TaskDialogButton("确定"));
            // owner 可为 null（窗口隐藏在托盘时无属主弹出）：TaskDialog 支持无属主显示，
            // 非空断言只是过编译器 nullable 检查，运行时传 null 是桌面居中显示。
            TaskDialog.ShowDialog(owner!, page);
        }
        catch
        {
            MessageBox.Show(owner, message, title, MessageBoxButtons.OK,
                icon == TaskDialogIcon.Error ? MessageBoxIcon.Error :
                icon == TaskDialogIcon.Warning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
    }

    /// <summary>多按钮确认：返回所选按钮文本，取消对话框返回 null。defaultIndex 为默认（回车）按钮下标。</summary>
    public static string? Choose(IWin32Window? owner, string title, string message,
        IReadOnlyList<string> buttons, int defaultIndex = 0, TaskDialogIcon? icon = null)
    {
        try
        {
            var page = new TaskDialogPage
            {
                Heading = title,
                Text = message,
                Icon = icon ?? TaskDialogIcon.Warning,
            };
            var created = new List<TaskDialogButton>();
            for (var i = 0; i < buttons.Count; i++)
            {
                var btn = new TaskDialogButton(buttons[i]);
                created.Add(btn);
                page.Buttons.Add(btn);
            }
            if (defaultIndex >= 0 && defaultIndex < created.Count)
                page.DefaultButton = created[defaultIndex];
            var result = TaskDialog.ShowDialog(owner!, page);
            return result?.Text;
        }
        catch
        {
            return ChooseFallback(owner, title, message, buttons, defaultIndex);
        }
    }

    private static string? ChooseFallback(IWin32Window? owner, string title, string message,
        IReadOnlyList<string> buttons, int defaultIndex = 0)
    {
        using var form = new Form { Text = title, Size = new Size(460, 190), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var lbl = new Label { Text = message, Dock = DockStyle.Top, Height = 100, Padding = new Padding(12) };
        form.Controls.Add(lbl);
        var flow = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 44, Padding = new Padding(8) };
        form.Controls.Add(flow);
        string? picked = null;
        Button? defaultButton = null;
        for (var i = 0; i < buttons.Count; i++)
        {
            var btn = new Button { Text = buttons[i], AutoSize = true };
            var captured = buttons[i];
            btn.Click += (_, _) => { picked = captured; form.Close(); };
            flow.Controls.Add(btn);
            if (i == defaultIndex) defaultButton = btn;
        }
        if (defaultButton is not null)
        {
            form.AcceptButton = defaultButton;
            defaultButton.Focus();
        }
        form.ShowDialog(owner);
        return picked;
    }
}
