using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace MiddlewareConsole.Ui;

/// <summary>
/// 自绘顶部标签栏 + 内容区。比原生 TabControl 更容易做出干净的选中态与间距。
/// </summary>
public sealed class NavTabs : Panel
{
    private readonly Panel _bar;
    private readonly Panel _content;
    private readonly List<TabButton> _buttons = [];
    private readonly List<Control> _pages = [];
    private int _selected = -1;

    public event EventHandler? SelectedIndexChanged;

    public NavTabs()
    {
        Dock = DockStyle.Fill;
        BackColor = Theme.Background;

        _bar = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Theme.Card };
        _bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, _bar.Height - 1, _bar.Width, _bar.Height - 1);
        };
        _content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Background };
        Controls.Add(_content);
        Controls.Add(_bar);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => _selected;
        set
        {
            if (value < 0 || value >= _pages.Count || value == _selected) return;
            if (_selected >= 0)
            {
                _pages[_selected].Visible = false;
                _buttons[_selected].Selected = false;
            }
            _selected = value;
            _pages[_selected].Visible = true;
            _pages[_selected].BringToFront();
            _buttons[_selected].Selected = true;
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public Control? SelectedPage => _selected >= 0 && _selected < _pages.Count ? _pages[_selected] : null;

    public void AddPage(string title, Control page)
    {
        var index = _pages.Count;
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _content.Controls.Add(page);
        _pages.Add(page);

        var button = new TabButton(title)
        {
            Location = new Point(16 + index * 112, 0),
            Size = new Size(112, 54),
        };
        button.Click += (_, _) => SelectedIndex = index;
        _bar.Controls.Add(button);
        _buttons.Add(button);

        if (_selected < 0) SelectedIndex = 0;
    }
}

internal sealed class TabButton : Button
{
    private bool _selected;
    private bool _hover;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected
    {
        get => _selected;
        set { _selected = value; Invalidate(); }
    }

    public TabButton(string text)
    {
        Text = text;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Theme.Card;
        ForeColor = Theme.Muted;
        Cursor = Cursors.Hand;
        Font = Theme.Body;
        TabStop = true;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var back = _selected ? Theme.Card : _hover ? Theme.Hover : Theme.Card;
        using (var brush = new SolidBrush(back))
            e.Graphics.FillRectangle(brush, ClientRectangle);

        var fore = _selected ? Theme.Text : Theme.Muted;
        var font = _selected ? Theme.H3 : Theme.Body;
        TextRenderer.DrawText(e.Graphics, Text, font, ClientRectangle, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

        if (_selected)
        {
            using var accent = new SolidBrush(Theme.Green);
            var width = Math.Max(28, Width / 2);
            e.Graphics.FillRectangle(accent, (Width - width) / 2, Height - 3, width, 3);
        }
        if (Focused)
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 4);
        }
    }
}
