# Generates src/ReadyDataBackup/Assets/app.ico and logo.png (shield + check mark). Run with Windows PowerShell.
param([string]$OutDir = (Join-Path $PSScriptRoot "..\src\ReadyDataBackup\Assets"))
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

function New-ShieldBitmap([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.PixelOffsetMode = 'HighQuality'; $g.Clear([System.Drawing.Color]::Transparent)
    $s = $size / 256.0
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.StartFigure()
    $p.AddLine([float](128*$s), [float](14*$s), [float](226*$s), [float](50*$s))
    $p.AddBezier([float](226*$s), [float](50*$s), [float](230*$s), [float](150*$s), [float](190*$s), [float](205*$s), [float](128*$s), [float](244*$s))
    $p.AddBezier([float](128*$s), [float](244*$s), [float](66*$s), [float](205*$s), [float](26*$s), [float](150*$s), [float](30*$s), [float](50*$s))
    $p.CloseFigure()
    $rect = New-Object System.Drawing.RectangleF 0, 0, $size, $size
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 64, 150, 255)), ([System.Drawing.Color]::FromArgb(255, 20, 78, 196)), 60.0
    $g.FillPath($brush, $p)
    $edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(90, 255, 255, 255)), ([float][Math]::Max(1, 6*$s))
    $g.DrawPath($edge, $p)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), ([float][Math]::Max(1.6, 24*$s))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $pts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([float](78*$s)), ([float](130*$s))),
        (New-Object System.Drawing.PointF ([float](114*$s)), ([float](166*$s))),
        (New-Object System.Drawing.PointF ([float](180*$s)), ([float](96*$s))))
    $g.DrawLines($pen, $pts)
    $g.Dispose()
    return $bmp
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
foreach ($sz in $sizes) {
    $bmp = New-ShieldBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngs += ,@($sz, $ms.ToArray())
    if ($sz -eq 128) { $bmp.Save((Join-Path $OutDir "logo.png"), [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($e in $pngs) {
    $sz = $e[0]; $data = $e[1]
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$data.Length); $w.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($e in $pngs) { $w.Write([byte[]]$e[1]) }
$w.Flush()
[System.IO.File]::WriteAllBytes((Join-Path $OutDir "app.ico"), $out.ToArray())
"Wrote $(Join-Path $OutDir 'app.ico') and logo.png"
