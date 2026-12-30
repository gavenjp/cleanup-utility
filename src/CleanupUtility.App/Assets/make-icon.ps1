# Draws the app icon. Usage (from this folder):
#   powershell -File make-icon.ps1 -OutIco app.ico -PreviewPng logo.png
# Sizes up to 64 px are stored as bitmaps (every Windows API reads them); 128 and 256 as PNG.
param([string]$OutIco, [string]$PreviewPng)
Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Render([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap $S, $S, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $k = $S / 256.0

    # Background tile: blue gradient rounded square (app accent colours)
    $pad = [Math]::Max(0.5, 8 * $k)
    $tile = New-RoundRect $pad $pad ($S - 2 * $pad) ($S - 2 * $pad) (52 * $k)
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF 0, 0), (New-Object System.Drawing.PointF $S, $S),
        [System.Drawing.Color]::FromArgb(255, 0x5A, 0xAE, 0xFF), [System.Drawing.Color]::FromArgb(255, 0x24, 0x5C, 0xC4))
    $g.FillPath($grad, $tile)

    # Sword behind the ring, hilt bottom-left, tip top-right, its axis through the ring's centre.
    # Drawn along +x in a frame measured in 256-px units, then turned 45 degrees.
    # Left out at 24 px and below, where it would blur into the ring.
    $sword = $S -gt 24
    if ($sword) {
        $g.TranslateTransform(124 * $k, 132 * $k)
        $g.RotateTransform(-45)
        $g.ScaleTransform($k, $k)
        $C = { param($a, $r, $gg, $b) [System.Drawing.Color]::FromArgb($a, $r, $gg, $b) }
        $P = { param($x, $y) New-Object System.Drawing.PointF $x, $y }
        $gold = & $C 255 0xF5 0xBE 0x4F
        $goldDark = & $C 255 0xB0 0x7A 0x22

        $blade = [System.Drawing.PointF[]]@((& $P -78 -11), (& $P 104 -11), (& $P 132 0), (& $P 104 11), (& $P -78 11))
        $outline = New-Object System.Drawing.Pen (& $C 170 0x12 0x33 0x6B), 5
        $outline.LineJoin = 'Round'
        $g.DrawPolygon($outline, $blade)
        $steel = New-Object System.Drawing.Drawing2D.LinearGradientBrush((& $P 0 -11), (& $P 0 11),
            (& $C 255 0xFA 0xFC 0xFF), (& $C 255 0xA3 0xB1 0xC6))
        $g.FillPolygon($steel, $blade)
        $ridge = New-Object System.Drawing.Pen (& $C 255 0x8B 0x99 0xAF), 2.5
        $g.DrawLine($ridge, -76, 0, 116, 0)

        # Grip with gold wraps, then the pommel
        $grip = New-Object System.Drawing.SolidBrush (& $C 255 0x3E 0x2C 0x22)
        $g.FillRectangle($grip, -114, -7, 28, 14)
        $wrap = New-Object System.Drawing.Pen $gold, 2.5
        foreach ($x in -109, -101, -93) { $g.DrawLine($wrap, $x, -7, ($x + 5), 7) }
        $pom = New-Object System.Drawing.Drawing2D.GraphicsPath
        $pom.AddEllipse(-133, -11, 22, 22)
        $g.FillPath((New-Object System.Drawing.SolidBrush $gold), $pom)
        $g.DrawPath((New-Object System.Drawing.Pen $goldDark, 2.5), $pom)

        # Crossguard, just outside the ring
        $guard = New-RoundRect -88 -32 13 64 6
        $g.FillPath((New-Object System.Drawing.SolidBrush $gold), $guard)
        $g.DrawPath((New-Object System.Drawing.Pen $goldDark, 2.5), $guard)
        $g.ResetTransform()
    }

    # Disk-usage donut: white ring with a green "freed" slice pulled out
    $cx = 124 * $k; $cy = 132 * $k
    $R = if ($sword) { 70 * $k } else { 78 * $k }
    $thick = if ($S -le 24) { 40 * $k } else { 30 * $k }
    $ringR = $R - $thick / 2
    # Soft dark edge so the white ring stands clear of the blade behind it
    if ($sword) {
        $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(70, 0x10, 0x2E, 0x66)), ($thick + 8 * $k)
        $g.DrawArc($edge, $cx - $ringR, $cy - $ringR, 2 * $ringR, 2 * $ringR, 20, 280)
    }
    $white = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $thick
    $white.StartCap = 'Flat'; $white.EndCap = 'Flat'
    $g.DrawArc($white, $cx - $ringR, $cy - $ringR, 2 * $ringR, 2 * $ringR, 20, 280)

    # Freed slice, offset outward (toward top-right)
    $ang = (300 + 20 + 360) / 2.0 % 360   # middle of the gap = 340 deg
    $rad = $ang * [Math]::PI / 180
    $off = 14 * $k
    $sx = $cx + [Math]::Cos($rad) * $off; $sy = $cy + [Math]::Sin($rad) * $off
    $green = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 0x3D, 0xDC, 0x97)), $thick
    $g.DrawArc($green, $sx - $ringR, $sy - $ringR, 2 * $ringR, 2 * $ringR, 304, 72)

    # Glint on the sword's tip (skip at tiny sizes)
    if ($sword) {
        $px = 217 * $k; $py = 39 * $k; $a = 20 * $k; $b = 4.5 * $k
        $pts = @(
            (New-Object System.Drawing.PointF $px, ($py - $a)),
            (New-Object System.Drawing.PointF ($px + $b), ($py - $b)),
            (New-Object System.Drawing.PointF ($px + $a), $py),
            (New-Object System.Drawing.PointF ($px + $b), ($py + $b)),
            (New-Object System.Drawing.PointF $px, ($py + $a)),
            (New-Object System.Drawing.PointF ($px - $b), ($py + $b)),
            (New-Object System.Drawing.PointF ($px - $a), $py),
            (New-Object System.Drawing.PointF ($px - $b), ($py - $b)))
        $g.FillPolygon([System.Drawing.Brushes]::White, $pts)
    }
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
function To-Dib($b) {
    # Classic 32-bit BGRA DIB entry (height doubled, bottom-up) plus a 1-bpp AND mask.
    $s = $b.Width
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $ms
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write([uint32]40); $w.Write([int32]$s); $w.Write([int32]($s * 2))
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]0)
    $w.Write([uint32]($s * $s * 4 + $maskRow * $s)); $w.Write([int32]0); $w.Write([int32]0)
    $w.Write([uint32]0); $w.Write([uint32]0)
    for ($y = $s - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $s; $x++) {
            $c = $b.GetPixel($x, $y)
            $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A)
        }
    }
    for ($y = $s - 1; $y -ge 0; $y--) {
        $row = New-Object byte[] $maskRow
        for ($x = 0; $x -lt $s; $x++) {
            if ($b.GetPixel($x, $y).A -eq 0) { $row[$x -shr 3] = $row[$x -shr 3] -bor (0x80 -shr ($x -band 7)) }
        }
        $w.Write($row)
    }
    $w.Flush()
    return ,$ms.ToArray()
}

$pngs = foreach ($s in $sizes) {
    $b = Render $s
    if ($s -eq 256 -and $PreviewPng) { $b.Save($PreviewPng, [System.Drawing.Imaging.ImageFormat]::Png) }
    if ($s -ge 128) {
        $ms = New-Object System.IO.MemoryStream
        $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bytes = $ms.ToArray()
    } else {
        $bytes = To-Dib $b
    }
    $b.Dispose()
    ,$bytes
}

$fs = [System.IO.File]::Create($OutIco)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $len = $pngs[$i].Length
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$len); $w.Write([uint32]$offset)
    $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Close()
"wrote $OutIco ($((Get-Item $OutIco).Length) bytes)"
