<#
.SYNOPSIS
    Builds the Ready Data Backup installer (one Setup for the backup server's app and for the companion on the other
    PCs), plus the companion's own installer.

.DESCRIPTION
    1. Publishes a self-contained Windows x64 build to dist\ReadyDataBackup\ (ReadyDataBackup.exe, which includes
       .NET, ASP.NET Core and the web dashboard, plus a few native WPF DLLs). The target machine needs nothing else.
    2. Publishes the companion to dist\ReadyDataBackupCompanion\ as one small framework-dependent exe (its installer
       adds the .NET 10 Desktop Runtime when a PC doesn't have it), plus its Windows 11 right-click menu handler and
       identity package (src\ReadyDataBackup.ShellMenu\build.ps1; needs Visual Studio Build Tools with C++).
    3. Compiles the apps' installers with Inno Setup 6: installer\ReadyDataBackup.iss into
       dist\parts\ReadyDataBackupServer-Setup.exe, and installer\ReadyDataBackupCompanion.iss into
       dist\ReadyDataBackupCompanion-Setup-<version>.exe (released on its own too: companions before 1.1 update
       with it) and a copy in dist\parts.
    4. Compiles installer\ReadyDataBackupSetup.iss, the installer for both apps that asks which one a PC gets, into
       dist\ReadyDataBackup-Setup-<version>.exe, and writes a .sha256 next to both released installers.
    Inno Setup is found on PATH, in %LOCALAPPDATA%\Programs\Inno Setup 6 or in Program Files; or pass -Iscc.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File tools\publish.ps1
#>
param(
    [string]$Output = (Join-Path $PSScriptRoot "..\dist\ReadyDataBackup"),
    [string]$CompanionOutput = (Join-Path $PSScriptRoot "..\dist\ReadyDataBackupCompanion"),
    [string]$Iscc
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$Output = [IO.Path]::GetFullPath($Output)
$CompanionOutput = [IO.Path]::GetFullPath($CompanionOutput)

foreach ($dir in $Output, $CompanionOutput) { if (Test-Path $dir) { Remove-Item $dir -Recurse -Force } }

# Native WPF libraries stay next to the exe (not self-extracted to %TEMP%), which is more robust
# when the scheduled tasks run the exe as SYSTEM.
dotnet publish "$root\src\ReadyDataBackup\ReadyDataBackup.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -p:DebugType=none `
    -o $Output
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }
Copy-Item "$root\README.md" $Output

dotnet publish "$root\src\ReadyDataBackup.Companion\ReadyDataBackup.Companion.csproj" `
    -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:DebugType=none `
    -o $CompanionOutput
if ($LASTEXITCODE -ne 0) { throw "dotnet publish of the companion failed (exit $LASTEXITCODE)" }

$version = (Get-Item "$Output\ReadyDataBackup.exe").VersionInfo.ProductVersion -replace '\+.*$', ''

# The companion's Windows 11 right-click menu entry (C++ handler + unsigned identity package). Without the C++ build
# tools the installer still works; the entry is then only under "Show more options".
try {
    & "$root\src\ReadyDataBackup.ShellMenu\build.ps1" -OutDir $CompanionOutput -Version $version
}
catch {
    Write-Warning "The Windows 11 right-click menu entry was not built: $($_.Exception.Message)"
}

foreach ($dir in $Output, $CompanionOutput) {
    Write-Host $dir
    Get-ChildItem $dir | Format-Table Name, @{ n = "Size (MB)"; e = { [math]::Round($_.Length / 1MB, 2) } } -AutoSize
}

if (-not $Iscc) {
    $Iscc = @(
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source,
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
        (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")
    ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}
if (-not $Iscc) {
    Write-Warning "Inno Setup 6 (ISCC.exe) was not found, so no installer was built. Install it from https://jrsoftware.org/isdl.php or pass -Iscc. The published files are in $Output and $CompanionOutput."
    exit 1
}

$parts = Join-Path $root "dist\parts"
if (Test-Path $parts) { Remove-Item $parts -Recurse -Force }
New-Item -ItemType Directory $parts | Out-Null

# The app's own installer only goes inside the installer for both apps.
& $Iscc /Qp "/DAppVersion=$version" "/DSourceDir=$Output" "/O$parts" "/FReadyDataBackupServer-Setup" "$root\installer\ReadyDataBackup.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for the app (exit $LASTEXITCODE)" }
& $Iscc /Qp "/DAppVersion=$version" "/DSourceDir=$CompanionOutput" "$root\installer\ReadyDataBackupCompanion.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for the companion (exit $LASTEXITCODE)" }
Copy-Item (Join-Path $root "dist\ReadyDataBackupCompanion-Setup-$version.exe") (Join-Path $parts "ReadyDataBackupCompanion-Setup.exe")
& $Iscc /Qp "/DAppVersion=$version" "/DPartsDir=$parts" "$root\installer\ReadyDataBackupSetup.iss"
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed for the installer for both apps (exit $LASTEXITCODE)" }

Write-Host ""
foreach ($name in "ReadyDataBackup-Setup-$version.exe", "ReadyDataBackupCompanion-Setup-$version.exe") {
    $setup = Join-Path $root "dist\$name"
    # The checksum goes in the GitHub release next to the installer; the built-in updaters check it.
    $hash = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$setup.sha256", "$hash  $name`n", (New-Object Text.UTF8Encoding $false))
    Write-Host "Installer: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB), SHA-256 $hash"
}
