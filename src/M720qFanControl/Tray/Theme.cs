using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace M720qFanControl.Tray;

static class Theme
{
    public static readonly Color Background = Color.FromArgb(32, 32, 32);
    public static readonly Color Card = Color.FromArgb(43, 43, 43);
    public static readonly Color CardHover = Color.FromArgb(52, 52, 52);
    public static readonly Color CardPressed = Color.FromArgb(38, 38, 38);
    public static readonly Color Stroke = Color.FromArgb(58, 58, 58);
    public static readonly Color Text = Color.FromArgb(255, 255, 255);
    public static readonly Color TextDim = Color.FromArgb(170, 170, 170);
    public static readonly Color TextFaint = Color.FromArgb(110, 110, 110);
    public static readonly Color Good = Color.FromArgb(108, 203, 95);
    public static readonly Color Warn = Color.FromArgb(252, 185, 0);
    public static readonly Color Hot = Color.FromArgb(255, 99, 97);
    public static readonly Color Accent = ReadAccent();
    public static readonly Color OnAccent = Color.FromArgb(0, 0, 0);

    /// <summary>Windows accent colour as shown on dark surfaces (AccentPalette entry "Light 2").</summary>
    static Color ReadAccent()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (k?.GetValue("AccentPalette") is byte[] p && p.Length >= 8) return Color.FromArgb(p[4], p[5], p[6]);
        }
        catch { }
        return Color.FromArgb(76, 194, 255);
    }

    public static Color TempColor(double t) => t >= 85 ? Hot : t >= 70 ? Warn : Text;

    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public static Color WithAlpha(Color c, int a) => Color.FromArgb(Math.Clamp(a, 0, 255), c);

    // ---------- fonts (cached per pixel size) ----------
    static readonly Dictionary<(string, float, FontStyle), Font> Fonts = [];

    public static Font Font(float px, FontStyle style = FontStyle.Regular, string family = "Segoe UI")
    {
        px = MathF.Round(px * 2) / 2;
        if (!Fonts.TryGetValue((family, px, style), out var f))
            Fonts[(family, px, style)] = f = new Font(family, px, style, GraphicsUnit.Pixel);
        return f;
    }

    public static Font Semibold(float px) => Font(px, FontStyle.Regular, "Segoe UI Semibold");

    static string? _iconFamily;
    public static Font Icons(float px)
    {
        _iconFamily ??= FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        return Font(px, FontStyle.Regular, _iconFamily);
    }
}

static class Draw
{
    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0.5f) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, RectangleF r, float radius, Color c)
    {
        using var path = Round(r, radius);
        using var b = new SolidBrush(c);
        g.FillPath(b, path);
    }

    public static void StrokeRound(Graphics g, RectangleF r, float radius, Color c, float width = 1)
    {
        using var path = Round(r, radius);
        using var pen = new Pen(c, width);
        g.DrawPath(pen, path);
    }

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
    }

    public static void Text(Graphics g, string s, Font f, Color c, RectangleF r,
        TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter)
    {
        TextRenderer.DrawText(g, s, f, Rectangle.Round(r), c, flags | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    /// <summary>Four-blade fan symbol.</summary>
    public static void Fan(Graphics g, PointF c, float radius, Color color, float angle = 0)
    {
        var state = g.Save();
        g.TranslateTransform(c.X, c.Y);
        g.RotateTransform(angle);
        using var b = new SolidBrush(color);
        for (int i = 0; i < 4; i++)
        {
            using var blade = new GraphicsPath();
            // a curved petal from the hub out to the rim
            blade.AddBezier(0, -radius * 0.18f, radius * 0.55f, -radius * 0.35f, radius * 0.62f, -radius * 0.95f, radius * 0.05f, -radius);
            blade.AddBezier(radius * 0.05f, -radius, -radius * 0.32f, -radius * 0.82f, -radius * 0.28f, -radius * 0.35f, 0, -radius * 0.18f);
            g.FillPath(b, blade);
            g.RotateTransform(90);
        }
        g.FillEllipse(b, -radius * 0.24f, -radius * 0.24f, radius * 0.48f, radius * 0.48f);
        g.Restore(state);
    }

    public static Size Measure(string s, Font f) =>
        TextRenderer.MeasureText(s, f, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
}
