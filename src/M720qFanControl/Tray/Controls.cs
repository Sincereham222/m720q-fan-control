using System.ComponentModel;

namespace M720qFanControl.Tray;

/// <summary>Base for the owner-drawn controls: double buffered, DPI scale helper.</summary>
abstract class PaintedControl : Control
{
    protected PaintedControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Theme.Background;
        ForeColor = Theme.Text;
    }

    protected float S => DeviceDpi / 96f;
    protected bool Hovered { get; private set; }
    protected bool Pressed { get; private set; }

    protected override void OnMouseEnter(EventArgs e) { Hovered = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { Hovered = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { Pressed = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { Pressed = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(BackColor);
}

/// <summary>Segmented selector (like a WinUI SelectorBar / pivot pill).</summary>
sealed class Segmented : PaintedControl
{
    string[] _items = [];
    int _selected = -1, _hover = -1;
    public bool Compact { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string[] Items { get => _items; set { _items = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex { get => _selected; set { if (_selected != value) { _selected = value; Invalidate(); } } }

    /// <summary>Raised only for user clicks.</summary>
    public event EventHandler? SelectionChanged;

    public Segmented() { Cursor = Cursors.Hand; }

    RectangleF Cell(int i) { float w = (float)Width / _items.Length; return new RectangleF(i * w, 0, w, Height); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        int h = _items.Length == 0 ? -1 : Math.Clamp((int)(e.X / ((float)Width / _items.Length)), 0, _items.Length - 1);
        if (h != _hover) { _hover = h; Invalidate(); }
        base.OnMouseMove(e);
    }

    protected override void OnMouseLeave(EventArgs e) { _hover = -1; base.OnMouseLeave(e); }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && _hover >= 0 && _hover != _selected)
        {
            _selected = _hover; Invalidate();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        base.OnMouseClick(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Draw.Smooth(g);
        float r = (Compact ? 6 : 8) * S;
        var outer = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        Draw.FillRound(g, outer, r, Compact ? Theme.Background : Theme.Card);
        Draw.StrokeRound(g, outer, r, Theme.Stroke);
        for (int i = 0; i < _items.Length; i++)
        {
            var c = Cell(i);
            var inner = RectangleF.Inflate(c, -3 * S, -3 * S);
            if (i == _selected) Draw.FillRound(g, inner, r - 2 * S, Theme.Accent);
            else if (i == _hover) Draw.FillRound(g, inner, r - 2 * S, Theme.CardHover);
            var font = i == _selected ? Theme.Semibold((Compact ? 12 : 13) * S) : Theme.Font((Compact ? 12 : 13) * S);
            var color = i == _selected ? Theme.OnAccent : i == _hover ? Theme.Text : Theme.TextDim;
            Draw.Text(g, _items[i], font, color, c, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }
}

/// <summary>Horizontal slider in the Windows 11 style.</summary>
sealed class Slider : PaintedControl
{
    double _value;
    bool _dragging;
    public double Minimum { get; set; } = 0;
    public double Maximum { get; set; } = 100;
    public double Step { get; set; } = 1;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get => _value;
        set { var v = Snap(value); if (v != _value) { _value = v; Invalidate(); } }
    }

    public bool Dragging => _dragging;

    /// <summary>While dragging / on each key press.</summary>
    public event EventHandler? ValueChanged;
    /// <summary>On release, or after a key / wheel change.</summary>
    public event EventHandler? Committed;

    public Slider() { Cursor = Cursors.Hand; SetStyle(ControlStyles.Selectable, true); TabStop = true; }

    double Snap(double v) => Math.Clamp(Math.Round(v / Step) * Step, Minimum, Maximum);
    float Pad => 10 * S;
    float XOf(double v) => Pad + (float)((v - Minimum) / (Maximum - Minimum)) * (Width - 2 * Pad);

    void SetFromX(int x, bool commit)
    {
        var v = Snap(Minimum + (x - Pad) / (Width - 2 * Pad) * (Maximum - Minimum));
        if (v != _value) { _value = v; Invalidate(); ValueChanged?.Invoke(this, EventArgs.Empty); }
        if (commit) Committed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus(); _dragging = true; Capture = true; SetFromX(e.X, false);
    }

    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (_dragging) SetFromX(e.X, false); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!_dragging) return;
        _dragging = false; Capture = false; SetFromX(e.X, true);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        Nudge(e.Delta > 0 ? Step : -Step);
        if (e is HandledMouseEventArgs h) h.Handled = true;
    }

    protected override bool IsInputKey(Keys k) => k is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(k);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Left or Keys.Down) Nudge(-Step);
        else if (e.KeyCode is Keys.Right or Keys.Up) Nudge(Step);
        base.OnKeyDown(e);
    }

    void Nudge(double d)
    {
        var v = Snap(_value + d);
        if (v == _value) return;
        _value = v; Invalidate();
        ValueChanged?.Invoke(this, EventArgs.Empty);
        Committed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Draw.Smooth(g);
        float cy = Height / 2f, th = 4 * S, x = XOf(_value);
        Draw.FillRound(g, new RectangleF(Pad, cy - th / 2, Width - 2 * Pad, th), th / 2, Theme.TextFaint);
        Draw.FillRound(g, new RectangleF(Pad, cy - th / 2, x - Pad, th), th / 2, Theme.Accent);
        float ro = 10 * S, ri = (_dragging ? 5 : Hovered ? 7 : 6) * S;
        using (var b = new SolidBrush(Color.FromArgb(69, 69, 69))) g.FillEllipse(b, x - ro, cy - ro, 2 * ro, 2 * ro);
        using (var p = new Pen(Theme.Stroke, 1)) g.DrawEllipse(p, x - ro, cy - ro, 2 * ro, 2 * ro);
        using (var b = new SolidBrush(Theme.Accent)) g.FillEllipse(b, x - ri, cy - ri, 2 * ri, 2 * ri);
        if (Focused && !_dragging)
            using (var p = new Pen(Theme.WithAlpha(Theme.Text, 90), 1)) g.DrawEllipse(p, x - ro - 2 * S, cy - ro - 2 * S, 2 * ro + 4 * S, 2 * ro + 4 * S);
    }
}

/// <summary>On/off switch.</summary>
sealed class Toggle : PaintedControl
{
    bool _on;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Checked { get => _on; set { if (_on != value) { _on = value; Invalidate(); } } }
    public event EventHandler? CheckedChanged;

    public Toggle() { Cursor = Cursors.Hand; }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        _on = !_on; Invalidate();
        CheckedChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Draw.Smooth(g);
        float h = 20 * S, w = 40 * S;
        var r = new RectangleF(Width - w - 1, (Height - h) / 2, w, h);
        if (_on) Draw.FillRound(g, r, h / 2, Hovered ? Theme.Mix(Theme.Accent, Color.White, 0.12) : Theme.Accent);
        else
        {
            Draw.FillRound(g, r, h / 2, Hovered ? Theme.CardHover : Theme.Card);
            Draw.StrokeRound(g, r, h / 2, Theme.TextDim);
        }
        float k = (Hovered ? 14 : 12) * S;
        float kx = _on ? r.Right - h / 2 - k / 2 : r.X + h / 2 - k / 2;
        using var b = new SolidBrush(_on ? Theme.OnAccent : Theme.TextDim);
        g.FillEllipse(b, kx, r.Y + (h - k) / 2, k, k);
    }
}

/// <summary>Flat rounded button; optional icon glyph (Segoe Fluent Icons).</summary>
sealed class FlatButton : PaintedControl
{
    public bool Primary { get; set; }
    public bool Subtle { get; set; }
    public string Glyph { get; set; } = "";

    public FlatButton() { Cursor = Cursors.Hand; }

    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Draw.Smooth(g);
        var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        float rad = 6 * S;
        if (Primary)
            Draw.FillRound(g, r, rad, Pressed ? Theme.Mix(Theme.Accent, Color.Black, 0.2) : Hovered ? Theme.Mix(Theme.Accent, Color.White, 0.1) : Theme.Accent);
        else if (!Subtle || Hovered)
        {
            Draw.FillRound(g, r, rad, Pressed ? Theme.CardPressed : Hovered ? Theme.CardHover : Theme.Card);
            if (!Subtle) Draw.StrokeRound(g, r, rad, Theme.Stroke);
        }
        var fg = Primary ? Theme.OnAccent : Enabled ? Theme.Text : Theme.TextFaint;
        if (Glyph.Length > 0 && Text.Length == 0)
        {
            Draw.Text(g, Glyph, Theme.Icons(16 * S), fg, new RectangleF(0, 0, Width, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        var font = Primary ? Theme.Semibold(13 * S) : Theme.Font(13 * S);
        if (Glyph.Length > 0)
        {
            var tw = Draw.Measure(Text, font).Width; float gw = 16 * S, gap = 8 * S;
            float x0 = (Width - (gw + gap + tw)) / 2;
            Draw.Text(g, Glyph, Theme.Icons(14 * S), fg, new RectangleF(x0, 0, gw, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            Draw.Text(g, Text, font, fg, new RectangleF(x0 + gw + gap, 0, tw + 2, Height));
        }
        else Draw.Text(g, Text, font, fg, new RectangleF(0, 0, Width, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}
