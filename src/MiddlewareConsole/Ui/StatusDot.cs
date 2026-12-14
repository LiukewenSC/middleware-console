using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace MiddlewareConsole.Ui;

/// <summary>12px 状态圆点。</summary>
public class StatusDot : Control
{
    private Color _dotColor = Theme.GrayDot;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DotColor
    {
        get => _dotColor;
        set { _dotColor = value; Invalidate(); }
    }

    public StatusDot()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        Size = new Size(12, 12);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new SolidBrush(_dotColor);
        var size = Math.Min(Width, Height) - 2;
        e.Graphics.FillEllipse(brush, 1, 1, size, size);
    }
}
