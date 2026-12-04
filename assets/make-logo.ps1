# Renders assets\logo.ico (16-256 px, PNG-compressed) from the same geometry as logo.svg.
# Run with Windows PowerShell:  powershell -NoProfile -File assets\make-logo.ps1
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot 'logo.ico'

function Render([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'
    $s = $size / 24.0
    $g.ScaleTransform($s, $s)

    # green tile (Meshwerk accent gradient)
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 5.0; $x = 0.5; $w = 23.0
    $tile.AddArc($x, $x, $r*2, $r*2, 180, 90); $tile.AddArc($x+$w-$r*2, $x, $r*2, $r*2, 270, 90)
    $tile.AddArc($x+$w-$r*2, $x+$w-$r*2, $r*2, $r*2, 0, 90); $tile.AddArc($x, $x+$w-$r*2, $r*2, $r*2, 90, 90)
    $tile.CloseFigure()
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0,0)), ([System.Drawing.PointF]::new(24,24)),
        ([System.Drawing.Color]::FromArgb(0x22,0xc5,0x5e)), ([System.Drawing.Color]::FromArgb(0x0f,0x7a,0x37))
    $g.FillPath($grad, $tile)

    # three swept blades
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0xf4,0xff,0xf7))
    for ($i = 0; $i -lt 3; $i++) {
        $st = $g.Save()
        $g.TranslateTransform(12, 12); $g.RotateTransform(120 * $i); $g.TranslateTransform(-12, -12)
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $p.AddBezier(12, 12, 11.2, 8, 12.2, 3.6, 15.6, 3.6)
        $p.AddBezier(15.6, 3.6, 19.4, 3.6, 19, 8.6, 12, 12)
        $p.CloseFigure()
        $g.FillPath($white, $p)
        $g.Restore($st)
    }
    # hub
    $g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x0f,0x7a,0x37))), 10.2, 10.2, 3.6, 3.6)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    return ,$ms.ToArray()
}

$sizes = 256, 64, 48, 32, 24, 16
$imgs = $sizes | ForEach-Object { ,(Render $_) }
$fs = [System.IO.File]::Create($out); $bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $imgs[$i].Length
    $bw.Write([byte]($sz % 256)); $bw.Write([byte]($sz % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$len); $bw.Write([uint32]$offset)
    $offset += $len
}
foreach ($img in $imgs) { $bw.Write($img) }
$bw.Close()
Write-Host "Wrote $out"
