using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace MiddlewareConsole.Ui;

public enum ButtonKind { Primary, Secondary, Danger, Ghost }

/// <summary>圆角扁平按钮：主操作绿色、次操作白底描边、危险操作为红字。</summary>
public class PillButton : Button
{
    private ButtonKind _kind = ButtonKind.Secondary;
    private bool _hover;
    private bool _down;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonKind Kind
    {
        get => _kind;
        set { _kind = value; Invalidate(); }
    }

    public PillButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Height = 32;
        Font = Theme.ButtonFont;
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
        BackColor = Theme.Card;
        ForeColor = Theme.Text;
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }
    protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); Invalidate(); }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (Width <= 1 || Height <= 1) return;

        var (back, fore, border) = Colors();
        using (var fillPath = CardPanel.RoundedRect(new Rectangle(0, 0, Width, Height), 6))
        using (var brush = new SolidBrush(back))
            e.Graphics.FillPath(brush, fillPath);
        if (border is not null)
        {
            using var borderPath = CardPanel.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 6);
            using var pen = new Pen(border.Value);
            e.Graphics.DrawPath(pen, borderPath);
        }
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private (Color Back, Color Fore, Color? Border) Colors()
    {
        if (!Enabled)
            return (Theme.Disabled, Theme.GrayDot, null);

        return Kind switch
        {
            ButtonKind.Primary => (_down ? Theme.GreenHover : _hover ? Theme.GreenHover : Theme.Green, Color.White, null),
            ButtonKind.Danger => (_down || _hover ? Theme.RedSoft : Theme.Card, Theme.Red, Theme.Border),
            ButtonKind.Ghost => (_hover ? Theme.Hover : Theme.Card, Theme.Text, null),
            _ => (_down || _hover ? Theme.Hover : Theme.Card, Theme.Text, Theme.Border),
        };
    }
}
