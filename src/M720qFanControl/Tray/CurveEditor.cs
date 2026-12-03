using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace M720qFanControl.Tray;

/// <summary>
/// Fan curve graph with draggable points. Drag a point to move it, double-click empty space to add
/// one, right-click a point (or select it and press Delete) to remove it. Arrow keys nudge the
/// selected point. Points snap to whole degrees / percent and stay in temperature order.
/// </summary>
sealed class CurveEditor : PaintedControl
{
    public const float TMin = 20, TMax = 100;

    List<PointF> _pts = [];
    int _hover = -1, _drag = -1, _selected = -1;
    Point _mouse;
    bool _mouseInside;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public double MinPercent { get; set; } = 25;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public double EmergencyTemp { get; set; } = 90;
    /// <summary>Live operating point (smoothed temperature, target duty), or null.</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public (double Temp, double Duty)? Live { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] public bool Inactive { get; set; }

    public bool IsEditing => _drag >= 0;

    /// <summary>A point was added, removed or released after dragging.</summary>
    public event EventHandler? Committed;

    public CurveEditor()
    {
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    public void SetPoints(IEnumerable<double[]> points)
    {
        if (_drag >= 0) return;
        _pts = points.Select(p => new PointF((float)p[0], (float)p[1])).OrderBy(p => p.X).ToList();
        if (_selected >= _pts.Count) _selected = -1;
        Invalidate();
    }

    public List<double[]> GetPoints() => _pts.Select(p => new double[] { p.X, p.Y }).ToList();

    // ---------- geometry ----------
    RectangleF Plot => new(40 * S, 14 * S, Width - 40 * S - 14 * S, Height - 14 * S - 28 * S);

    PointF ToScreen(float t, float pct)
    {
        var r = Plot;
        return new PointF(r.Left + (t - TMin) / (TMax - TMin) * r.Width, r.Bottom - pct / 100f * r.Height);
    }

    PointF ToValue(Point p)
    {
        var r = Plot;
        return new PointF(TMin + (p.X - r.Left) / r.Width * (TMax - TMin), (r.Bottom - p.Y) / r.Height * 100f);
    }

    int HitTest(Point p)
    {
        int best = -1; float bestD = 12 * S;
        for (int i = 0; i < _pts.Count; i++)
        {
            var s = ToScreen(_pts[i].X, _pts[i].Y);
            float d = MathF.Sqrt((s.X - p.X) * (s.X - p.X) + (s.Y - p.Y) * (s.Y - p.Y));
            if (d <= bestD) { best = i; bestD = d; }
        }
        return best;
    }

    PointF Constrain(int i, PointF v)
    {
        float lo = i > 0 ? _pts[i - 1].X + 1 : TMin;
        float hi = i < _pts.Count - 1 ? _pts[i + 1].X - 1 : TMax;
        if (hi < lo) hi = lo = _pts[i].X;   // hand-edited config with points closer than 1 degree
        return new PointF(Math.Clamp(MathF.Round(v.X), lo, hi), Math.Clamp(MathF.Round(v.Y), 0, 100));
    }

    // ---------- input ----------
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        int i = HitTest(e.Location);
        if (e.Button == MouseButtons.Left && i >= 0)
        {
            _drag = i; _selected = i; Capture = true; Invalidate();
        }
        else if (e.Button == MouseButtons.Right && i >= 0) RemovePoint(i);
        else if (e.Button == MouseButtons.Left) { _selected = -1; Invalidate(); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mouse = e.Location; _mouseInside = true;
        if (_drag >= 0)
        {
            var v = Constrain(_drag, ToValue(e.Location));
            if (v != _pts[_drag]) { _pts[_drag] = v; }
            Invalidate();
            return;
        }
        int h = HitTest(e.Location);
        if (h != _hover) { _hover = h; }
        Cursor = h >= 0 ? Cursors.SizeAll : Plot.Contains(e.Location) && _pts.Count < Shared.MaxPoints ? Cursors.Cross : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _mouseInside = false; _hover = -1; Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_drag < 0) return;
        _drag = -1; Capture = false; Invalidate();
        Committed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != MouseButtons.Left || HitTest(e.Location) >= 0 || !Plot.Contains(e.Location) || _pts.Count >= Shared.MaxPoints) return;
        var v = ToValue(e.Location);
        var p = new PointF(Math.Clamp(MathF.Round(v.X), TMin, TMax), Math.Clamp(MathF.Round(v.Y), 0, 100));
        if (_pts.Any(q => Math.Abs(q.X - p.X) < 1)) return;
        _pts.Add(p);
        _pts.Sort((a, b) => a.X.CompareTo(b.X));
        _selected = _pts.IndexOf(p);
        Invalidate();
        Committed?.Invoke(this, EventArgs.Empty);
    }

    void RemovePoint(int i)
    {
        if (_pts.Count <= 2) return;
        _pts.RemoveAt(i);
        _selected = -1; _hover = -1;
        Invalidate();
        Committed?.Invoke(this, EventArgs.Empty);
    }

    protected override bool IsInputKey(Keys k) => k is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(k);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_selected < 0 || _selected >= _pts.Count) return;
        if (e.KeyCode is Keys.Delete or Keys.Back) { RemovePoint(_selected); return; }
        float step = e.Shift ? 5 : 1;
        var p = _pts[_selected];
        var moved = e.KeyCode switch
        {
            Keys.Left => p with { X = p.X - step },
            Keys.Right => p with { X = p.X + step },
            Keys.Up => p with { Y = p.Y + step },
            Keys.Down => p with { Y = p.Y - step },
            _ => p,
        };
        moved = Constrain(_selected, moved);
        if (moved == p) return;
        _pts[_selected] = moved;
        Invalidate();
        Committed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnLostFocus(EventArgs e) { _selected = -1; Invalidate(); base.OnLostFocus(e); }

    // ---------- painting ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Draw.Smooth(g);
        var card = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        Draw.FillRound(g, card, 8 * S, Theme.Card);
        Draw.StrokeRound(g, card, 8 * S, Theme.Stroke);

        var r = Plot;
        var labelFont = Theme.Font(11 * S);
        using var grid = new Pen(Theme.WithAlpha(Theme.Text, 16), 1);

        // grid + axis labels
        for (int t = 20; t <= 100; t += 10)
        {
            var x = ToScreen(t, 0).X;
            g.DrawLine(grid, x, r.Top, x, r.Bottom);
            if (t % 20 == 0)
                Draw.Text(g, $"{t}°", labelFont, Theme.TextFaint, new RectangleF(x - 20 * S, r.Bottom + 6 * S, 40 * S, 14 * S), TextFormatFlags.HorizontalCenter | TextFormatFlags.Top);
        }
        for (int p = 0; p <= 100; p += 20)
        {
            var y = ToScreen(TMin, p).Y;
            g.DrawLine(grid, r.Left, y, r.Right, y);
            Draw.Text(g, $"{p}%", labelFont, Theme.TextFaint, new RectangleF(0, y - 7 * S, r.Left - 6 * S, 14 * S), TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }

        // minimum duty floor
        float yMin = ToScreen(TMin, (float)MinPercent).Y;
        using (var hatch = new HatchBrush(HatchStyle.WideUpwardDiagonal, Theme.WithAlpha(Theme.Text, 14), Color.Transparent))
            g.FillRectangle(hatch, r.Left, yMin, r.Width, r.Bottom - yMin);
        using (var dash = new Pen(Theme.WithAlpha(Theme.TextDim, 120), 1) { DashStyle = DashStyle.Dash })
            g.DrawLine(dash, r.Left, yMin, r.Right, yMin);
        Draw.Text(g, $"min {MinPercent:0}%", labelFont, Theme.TextFaint, new RectangleF(r.Left + 4 * S, yMin + 2 * S, 80 * S, 14 * S), TextFormatFlags.Left | TextFormatFlags.Top);

        // emergency line
        if (EmergencyTemp >= TMin && EmergencyTemp <= TMax)
        {
            float xe = ToScreen((float)EmergencyTemp, 0).X;
            using var ep = new Pen(Theme.WithAlpha(Theme.Hot, 150), 1.2f * S) { DashStyle = DashStyle.Dash };
            g.DrawLine(ep, xe, r.Top, xe, r.Bottom);
            Draw.Text(g, $"100% ≥{EmergencyTemp:0}°", labelFont, Theme.WithAlpha(Theme.Hot, 220),
                new RectangleF(xe - 90 * S, r.Top - 1 * S, 86 * S, 14 * S), TextFormatFlags.Right | TextFormatFlags.Top);
        }

        if (_pts.Count >= 2)
        {
            var accent = Inactive ? Theme.TextDim : Theme.Accent;
            // curve polyline, flat to the plot edges
            var line = new List<PointF>();
            if (_pts[0].X > TMin) line.Add(ToScreen(TMin, _pts[0].Y));
            line.AddRange(_pts.Select(p => ToScreen(p.X, p.Y)));
            if (_pts[^1].X < TMax) line.Add(ToScreen(TMax, _pts[^1].Y));

            var area = new List<PointF>(line) { new(line[^1].X, r.Bottom), new(line[0].X, r.Bottom) };
            using (var fill = new LinearGradientBrush(new RectangleF(r.Left, r.Top - 1, r.Width, r.Height + 2),
                       Theme.WithAlpha(accent, 70), Theme.WithAlpha(accent, 6), LinearGradientMode.Vertical))
                g.FillPolygon(fill, area.ToArray());
            using (var pen = new Pen(accent, 2.2f * S) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
                g.DrawLines(pen, line.ToArray());

            // live operating point
            if (Live is { } live && !Inactive)
            {
                float lt = (float)Math.Clamp(live.Temp, TMin, TMax), ld = (float)Math.Clamp(live.Duty, 0, 100);
                var lp = ToScreen(lt, ld);
                using (var cross = new Pen(Theme.WithAlpha(Theme.Text, 70), 1) { DashStyle = DashStyle.Dot })
                {
                    g.DrawLine(cross, lp.X, lp.Y, lp.X, r.Bottom);
                    g.DrawLine(cross, r.Left, lp.Y, lp.X, lp.Y);
                }
                float halo = 9 * S, dot = 4.5f * S;
                using (var b = new SolidBrush(Theme.WithAlpha(Theme.Text, 40))) g.FillEllipse(b, lp.X - halo, lp.Y - halo, 2 * halo, 2 * halo);
                using (var b = new SolidBrush(Theme.Text)) g.FillEllipse(b, lp.X - dot, lp.Y - dot, 2 * dot, 2 * dot);
            }

            // control points
            for (int i = 0; i < _pts.Count; i++)
            {
                var s = ToScreen(_pts[i].X, _pts[i].Y);
                bool active = i == _drag || i == _hover;
                float rad = (active ? 7 : 5.5f) * S;
                using (var b = new SolidBrush(i == _selected || i == _drag ? accent : Theme.Card)) g.FillEllipse(b, s.X - rad, s.Y - rad, 2 * rad, 2 * rad);
                using (var p = new Pen(accent, 2 * S)) g.DrawEllipse(p, s.X - rad, s.Y - rad, 2 * rad, 2 * rad);
            }

            // tooltip for the point being dragged / hovered, else the cursor position
            int tip = _drag >= 0 ? _drag : _hover;
            if (tip >= 0) DrawTip(g, ToScreen(_pts[tip].X, _pts[tip].Y), $"{_pts[tip].X:0}°C  ·  {_pts[tip].Y:0}%", r);
            else if (Live is { } l && !Inactive && !_mouseInside)
            {
                var lp = ToScreen((float)Math.Clamp(l.Temp, TMin, TMax), (float)Math.Clamp(l.Duty, 0, 100));
                DrawTip(g, lp, $"{l.Temp:0}°C  →  {l.Duty:0}%", r);
            }
        }
    }

    void DrawTip(Graphics g, PointF anchor, string text, RectangleF bounds)
    {
        var font = Theme.Semibold(12 * S);
        var size = Draw.Measure(text, font);
        float w = size.Width + 16 * S, h = size.Height + 10 * S;
        float x = Math.Clamp(anchor.X - w / 2, 2 * S, Width - w - 2 * S);
        float y = anchor.Y - h - 12 * S;
        if (y < 2 * S) y = anchor.Y + 12 * S;
        var box = new RectangleF(x, y, w, h);
        Draw.FillRound(g, box, 5 * S, Color.FromArgb(240, 24, 24, 24));
        Draw.StrokeRound(g, box, 5 * S, Theme.Stroke);
        Draw.Text(g, text, font, Theme.Text, box, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    static class Shared { public const int MaxPoints = FanConfig.MaxPoints; }
}
