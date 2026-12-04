using System.Drawing.Drawing2D;

namespace FanDeck;

/// <summary>
/// Small drag-to-edit fan curve. Drag points; double-click empty space to add;
/// right-click a point to remove it (minimum 2 points).
/// </summary>
public class CurveEditor : Control
{
    const float TMin = 20, TMax = 100;
    const int Pad = 22, R = 5;

    public List<CurvePoint> Points { get; set; } = new();
    public float? LiveTemp { get; set; }
    public event Action? CurveChanged;

    CurvePoint? _drag;

    public CurveEditor()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Panel;
        ForeColor = Theme.Text;
        Font = new Font("Segoe UI", 7.5f);
    }

    RectangleF Plot => new(Pad + 6, 6, Width - Pad - 12, Height - Pad - 6);

    PointF ToScreen(float t, float p)
    {
        var r = Plot;
        return new(r.Left + (t - TMin) / (TMax - TMin) * r.Width, r.Bottom - p / 100f * r.Height);
    }

    (float t, float p) FromScreen(Point pt)
    {
        var r = Plot;
        float t = TMin + (pt.X - r.Left) / r.Width * (TMax - TMin);
        float p = (r.Bottom - pt.Y) / r.Height * 100f;
        return (MathF.Round(Math.Clamp(t, TMin, TMax)), MathF.Round(Math.Clamp(p, 0, 100)));
    }

    CurvePoint? Hit(Point pt) => Points.FirstOrDefault(p =>
    {
        var s = ToScreen(p.Temp, p.Percent);
        return Math.Abs(s.X - pt.X) <= R + 3 && Math.Abs(s.Y - pt.Y) <= R + 3;
    });

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = Plot;
        using var grid = new Pen(Theme.Grid);
        using var txt = new SolidBrush(Theme.Dim);

        for (int t = 20; t <= 100; t += 20)
        {
            var x = ToScreen(t, 0).X;
            g.DrawLine(grid, x, r.Top, x, r.Bottom);
            g.DrawString($"{t}°", Font, txt, x - 8, r.Bottom + 3);
        }
        for (int p = 0; p <= 100; p += 50)
        {
            var y = ToScreen(TMin, p).Y;
            g.DrawLine(grid, r.Left, y, r.Right, y);
            g.DrawString($"{p}%", Font, txt, 0, y - 6);
        }

        var pts = Points.OrderBy(p => p.Temp).Select(p => ToScreen(p.Temp, p.Percent)).ToList();
        if (pts.Count > 0)
        {
            var line = new List<PointF> { new(r.Left, pts[0].Y) };
            line.AddRange(pts);
            line.Add(new(r.Right, pts[^1].Y));
            using var pen = new Pen(Theme.Accent, 2);
            g.DrawLines(pen, line.ToArray());
            using var dot = new SolidBrush(Theme.Accent);
            foreach (var p in pts) g.FillEllipse(dot, p.X - R, p.Y - R, R * 2, R * 2);
        }

        if (LiveTemp is float lt && lt >= TMin && lt <= TMax)
        {
            var x = ToScreen(lt, 0).X;
            using var hot = new Pen(Theme.Warn, 1) { DashStyle = DashStyle.Dash };
            g.DrawLine(hot, x, r.Top, x, r.Bottom);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        var hit = Hit(e.Location);
        if (e.Button == MouseButtons.Right && hit != null && Points.Count > 2)
        {
            Points.Remove(hit); Changed(); return;
        }
        if (e.Button == MouseButtons.Left) _drag = hit;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Cursor = Hit(e.Location) != null || _drag != null ? Cursors.Hand : Cursors.Default;
        if (_drag == null) return;
        (_drag.Temp, _drag.Percent) = FromScreen(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_drag != null) { _drag = null; Changed(); }
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        if (Hit(e.Location) != null) return;
        var (t, p) = FromScreen(e.Location);
        Points.Add(new CurvePoint(t, p));
        Changed();
    }

    void Changed() { Invalidate(); CurveChanged?.Invoke(); }
}
