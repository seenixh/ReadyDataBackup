<#
.SYNOPSIS
    Builds the companion's Windows 11 right-click menu entry: ReadyDataBackupShell.dll and ReadyDataBackupCompanion.msix.

.DESCRIPTION
    - ReadyDataBackupShell.dll: the menu handler (C++, ShellMenu.cpp). Needs Visual Studio Build Tools with the C++
      workload ("Desktop development with C++"), found with vswhere.
    - ReadyDataBackupCompanion.msix: the unsigned identity package (Package\AppxManifest.xml) that tells Windows 11
      about the handler. Packed with makeappx.exe from Microsoft's Microsoft.Windows.SDK.BuildTools NuGet package,
      which is restored on first use.
    Both go to -OutDir, next to ReadyDataBackupCompanion.exe. The installer registers the package on Windows 11.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File src\ReadyDataBackup.ShellMenu\build.ps1 -OutDir dist\ReadyDataBackupCompanion -Version 1.0.0
#>
param(
    [Parameter(Mandatory = $true)][string]$OutDir,
    [string]$Version = "1.0.0"
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("rdb-shellmenu-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory $work | Out-Null

try {
    # ---- The handler (C++) ----
    $vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
    $vs = if (Test-Path $vswhere) { & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath }
    if (-not $vs) {
        throw "The C++ compiler was not found. Install Visual Studio Build Tools with the C++ workload: " +
              "winget install --id Microsoft.VisualStudio.BuildTools --override `"--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended`""
    }
    $vcvars = Join-Path $vs "VC\Auxiliary\Build\vcvars64.bat"
    # A batch file keeps cmd's quoting simple.
    $script = Join-Path $work "build.cmd"
    @(
        "@echo off",
        "set `"PATH=$(Split-Path $vswhere);%PATH%`"",
        "call `"$vcvars`" >nul 2>&1 || exit /b 1",
        ("cl /nologo /LD /O2 /MT /EHsc /std:c++17 /W4 /WX /DUNICODE /D_UNICODE /Fo`"$work\ShellMenu.obj`" `"$here\ShellMenu.cpp`" " +
            "/link /DEF:`"$here\ShellMenu.def`" /OUT:`"$OutDir\ReadyDataBackupShell.dll`" /IMPLIB:`"$work\ReadyDataBackupShell.lib`"")
    ) | Set-Content -Path $script -Encoding ASCII
    # Windows PowerShell turns a native tool's error output into exceptions under "Stop"; the exit code decides here.
    $ErrorActionPreference = "Continue"
    & cmd.exe /c "`"$script`"" 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = "Stop"
    if ($code -ne 0) { throw "Compiling the menu handler failed (exit $code)." }

    # ---- The identity package ----
    $packages = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE ".nuget\packages" }
    $tools = Join-Path $packages "microsoft.windows.sdk.buildtools\10.0.28000.3231"
    if (-not (Test-Path $tools)) {
        dotnet restore "$here\SdkTools\SdkTools.csproj" -nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Restoring Microsoft.Windows.SDK.BuildTools failed." }
    }
    $makeappx = Get-ChildItem $tools -Recurse -Filter makeappx.exe | Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
    if (-not $makeappx) { throw "makeappx.exe was not found in $tools." }

    $package = Join-Path $work "package"
    Copy-Item "$here\Package" $package -Recurse
    $manifest = Join-Path $package "AppxManifest.xml"
    $parts = @($Version.Split('.') + @("0", "0", "0", "0"))[0..3]
    # Case-sensitive: the XML declaration's version="1.0" stays.
    (Get-Content $manifest -Raw) -creplace '(?<=\s)Version="[\d.]+"', "Version=`"$($parts -join '.')`"" | Set-Content $manifest -Encoding UTF8
    $msix = Join-Path $OutDir "ReadyDataBackupCompanion.msix"
    $output = & $makeappx.FullName pack /o /d $package /p $msix /nv 2>&1
    if ($LASTEXITCODE -ne 0) { $output | Write-Host; throw "makeappx failed (exit $LASTEXITCODE)." }
    Write-Host "Right-click menu: $OutDir\ReadyDataBackupShell.dll and $msix"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
