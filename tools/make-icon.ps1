<#
Builds every icon file from the drawings in tools\icons (black and gold: a backup ring around a drive, or around a PC for the companion).

  app.svg, companion.svg                 40 px and up
  app-small.svg, companion-small.svg     20 to 32 px (a bigger, heavier ring)
  app-16.svg, companion-16.svg           16 px (a smooth ring; the drive or PC drawn on the pixel grid)

Writes:
  src\ReadyDataBackup\Assets\app.ico, logo.png              the app, its installer and its tray icon
  src\ReadyDataBackup.Server\wwwroot\icon.png               the web dashboard
  src\ReadyDataBackup.Companion\Assets\app.ico, logo.png    the companion and its installer
  src\ReadyDataBackup.ShellMenu\Package\Assets\*.png        the companion's Windows 11 menu package

Microsoft Edge draws the SVGs. Run with Windows PowerShell:
  powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$art = Join-Path $PSScriptRoot "icons"
$edge = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw "Microsoft Edge is needed to draw the icons." }

$icoSizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

function Get-Drawing([string]$name, [int]$size) {
    if ($size -le 16) { "$name-16.svg" } elseif ($size -le 32) { "$name-small.svg" } else { "$name.svg" }
}

# Draws the icon at every size in one Edge screenshot with a transparent background. Returns @{ size = Bitmap }.
function Get-Renders([string]$name, [int[]]$sizes) {
    $work = Join-Path ([IO.Path]::GetTempPath()) ("rdb-icon-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
    New-Item -ItemType Directory $work | Out-Null
    try {
        $x = 0; $imgs = @(); $left = @{}
        foreach ($s in $sizes) {
            $file = Get-Drawing $name $s
            Copy-Item (Join-Path $art $file) $work -Force
            $imgs += "<img src='$file' style='position:absolute;left:${x}px;top:0;width:${s}px;height:${s}px'>"
            $left[$s] = $x; $x += $s + 4
        }
        $height = ($sizes | Measure-Object -Maximum).Maximum
        $html = "<!doctype html><html><head><meta charset='utf-8'><style>html,body{margin:0;background:transparent}</style></head><body>$($imgs -join '')</body></html>"
        [IO.File]::WriteAllText((Join-Path $work "page.html"), $html, (New-Object Text.UTF8Encoding $false))
        $shot = Join-Path $work "shot.png"
        $p = Start-Process $edge -PassThru -WindowStyle Hidden -ArgumentList @(
            "--headless=new", "--disable-gpu", "--hide-scrollbars", "--force-device-scale-factor=1",
            "--default-background-color=00000000", "`"--user-data-dir=$work\profile`"",
            "`"--screenshot=$shot`"", "--window-size=$x,$height", "`"file:///$($work -replace '\\', '/')/page.html`"")
        if (-not $p.WaitForExit(60000)) { $p.Kill(); throw "Edge didn't finish drawing the icons." }
        if (-not (Test-Path $shot)) { throw "Edge didn't save the icon drawing." }

        $sheet = [Drawing.Bitmap]::FromFile($shot)
        try {
            $result = @{}
            foreach ($s in $sizes) {
                $result[$s] = $sheet.Clone((New-Object Drawing.Rectangle $left[$s], 0, $s, $s), [Drawing.Imaging.PixelFormat]::Format32bppArgb)
            }
        } finally { $sheet.Dispose() }
        # The big drawing has a margin, so its corner must be see-through; if not, Edge ignored the transparent background.
        if ($result[$sizes[-1]].GetPixel(0, 0).A -ne 0) { throw "Edge drew the icons on a solid background." }
        return $result
    } finally {
        Start-Sleep -Milliseconds 500
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Save-Png([Drawing.Bitmap]$bmp, [string]$path) {
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $bmp.Save($path, [Drawing.Imaging.ImageFormat]::Png)
    Write-Host "  $($path.Substring($root.Length + 1))"
}

# An .ico whose entries are PNGs (Windows Vista and later read these at every size).
function Save-Ico([hashtable]$renders, [string]$path) {
    $pngs = foreach ($s in $icoSizes) {
        $ms = New-Object IO.MemoryStream
        $renders[$s].Save($ms, [Drawing.Imaging.ImageFormat]::Png)
        , @($s, $ms.ToArray())
    }
    $out = New-Object IO.MemoryStream
    $w = New-Object IO.BinaryWriter $out
    $w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$pngs.Count)
    $offset = 6 + 16 * $pngs.Count
    foreach ($e in $pngs) {
        $dim = if ($e[0] -ge 256) { 0 } else { $e[0] }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$e[1].Length); $w.Write([UInt32]$offset)
        $offset += $e[1].Length
    }
    foreach ($e in $pngs) { $w.Write([byte[]]$e[1]) }
    $w.Flush()
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    [IO.File]::WriteAllBytes($path, $out.ToArray())
    Write-Host "  $($path.Substring($root.Length + 1))"
}

Write-Host "Ready Data Backup:"
$app = Get-Renders "app" $icoSizes
Save-Ico $app (Join-Path $root "src\ReadyDataBackup\Assets\app.ico")
Save-Png $app[128] (Join-Path $root "src\ReadyDataBackup\Assets\logo.png")
Save-Png $app[256] (Join-Path $root "src\ReadyDataBackup.Server\wwwroot\icon.png")

Write-Host "Companion:"
$companion = Get-Renders "companion" ($icoSizes + 44, 50, 150)
Save-Ico $companion (Join-Path $root "src\ReadyDataBackup.Companion\Assets\app.ico")
Save-Png $companion[128] (Join-Path $root "src\ReadyDataBackup.Companion\Assets\logo.png")
$package = Join-Path $root "src\ReadyDataBackup.ShellMenu\Package\Assets"
Save-Png $companion[44] (Join-Path $package "Square44x44Logo.png")
Save-Png $companion[50] (Join-Path $package "StoreLogo.png")
Save-Png $companion[150] (Join-Path $package "Square150x150Logo.png")

foreach ($set in $app, $companion) { foreach ($b in $set.Values) { $b.Dispose() } }
