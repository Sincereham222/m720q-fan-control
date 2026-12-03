# Generates src\M720qFanControl\app.ico (fan symbol, PNG frames 16-256 px).
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\src\M720qFanControl\app.ico'
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$frames = foreach ($s in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    # dark disc with an accent ring
    $m = [Math]::Max(0.5, $s * 0.03)
    $bg = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 32, 32, 32))
    $g.FillEllipse($bg, $m, $m, $s - 2 * $m, $s - 2 * $m)
    $ring = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 76, 194, 255)), ([Math]::Max(1, $s * 0.06))
    $g.DrawEllipse($ring, $m + $ring.Width / 2, $m + $ring.Width / 2, $s - 2 * $m - $ring.Width, $s - 2 * $m - $ring.Width)
    # fan blades (same shape as Draw.Fan in Theme.cs)
    $r = $s * 0.34
    $g.TranslateTransform($s / 2, $s / 2); $g.RotateTransform(15)
    $b = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 76, 194, 255))
    for ($i = 0; $i -lt 4; $i++) {
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $p.AddBezier(0, -$r * 0.18, $r * 0.55, -$r * 0.35, $r * 0.62, -$r * 0.95, $r * 0.05, -$r)
        $p.AddBezier($r * 0.05, -$r, -$r * 0.32, -$r * 0.82, -$r * 0.28, -$r * 0.35, 0, -$r * 0.18)
        $g.FillPath($b, $p); $p.Dispose()
        $g.RotateTransform(90)
    }
    $g.FillEllipse($b, -$r * 0.24, -$r * 0.24, $r * 0.48, $r * 0.48)
    $g.Dispose()
    $ms = New-Object IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    , $ms.ToArray()
}
$fs = [IO.File]::Create($out)
$w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = $frames[$i]
    $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$d.Length); $w.Write([uint32]$offset)
    $offset += $d.Length
}
foreach ($d in $frames) { $w.Write($d) }
$w.Close()
"wrote $out"
