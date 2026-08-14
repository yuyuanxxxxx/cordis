#requires -Version 5.1
<#
.SYNOPSIS
  Build and install Cordis Desktop — the desktop wrapper around the DeepSeek
  Harness Web UI. Idempotent: safe to re-run after updates.

.DESCRIPTION
  1. Ensures the WebView2 SDK assemblies (build inputs) exist under lib\webview2,
     downloading them from NuGet when missing.
  2. Compiles src\Program.cs into dist\Cordis Desktop.exe with Roslyn csc
     (falls back to the .NET Framework csc), embedding build\app.ico.
  3. Copies the WebView2 DLLs next to the exe.
  4. Writes dist\settings.json on first run, pointing at the detected
     deepseek-harness repository checkout.
  5. Creates the desktop shortcut (unless -NoShortcut).

.EXAMPLE
  .\setup.ps1            # full build + install + desktop shortcut
  .\setup.ps1 -SkipBuild # re-install existing build (copy DLLs, fix shortcut)
  .\setup.ps1 -NoShortcut
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$NoShortcut
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$src  = Join-Path $root 'src\Program.cs'
$build = Join-Path $root 'build'
$lib  = Join-Path $root 'lib\webview2'
$dist = Join-Path $root 'dist'
$exe  = Join-Path $dist 'Cordis Desktop.exe'
$icon = Join-Path $build 'app.ico'

function Find-Csc {
    $candidates = @(
        'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe',
        'C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe',
        'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    throw 'csc.exe not found — install .NET Framework 4.8 or Visual Studio Build Tools'
}

function Ensure-WebView2Libs {
    if ((Test-Path (Join-Path $lib 'Microsoft.Web.WebView2.Core.dll')) -and
        (Test-Path (Join-Path $lib 'Microsoft.Web.WebView2.WinForms.dll')) -and
        (Test-Path (Join-Path $lib 'WebView2Loader.dll'))) {
        Write-Host 'WebView2 assemblies present in lib\webview2.' -ForegroundColor DarkGray
        return
    }
    Write-Host 'Downloading Microsoft.Web.WebView2 from NuGet…'
    $index = Invoke-RestMethod 'https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/index.json'
    $version = ($index.versions | Where-Object { $_ -notmatch '-' } | Select-Object -Last 1)
    $tmp = Join-Path $env:TEMP 'webview2.nupkg'
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg" -OutFile $tmp
    $extract = Join-Path $env:TEMP 'webview2-extract'
    if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
    Expand-Archive $tmp $extract
    New-Item -ItemType Directory -Force -Path $lib | Out-Null
    Copy-Item (Join-Path $extract 'lib\net462\Microsoft.Web.WebView2.Core.dll') $lib
    Copy-Item (Join-Path $extract 'lib\net462\Microsoft.Web.WebView2.WinForms.dll') $lib
    Copy-Item (Join-Path $extract 'runtimes\win-x64\native\WebView2Loader.dll') $lib
    Remove-Item -Recurse -Force $extract, $tmp
    Write-Host "WebView2 $version assemblies installed." -ForegroundColor Green
}

function Find-RepoPath {
    $direct = 'D:\cordis2\deepseek-harness'
    $near = Join-Path (Split-Path $root -Parent) 'deepseek-harness'
    foreach ($candidate in @($near, $direct)) {
        if ((Test-Path (Join-Path $candidate 'apps\cli\src\bin.ts'))) { return $candidate }
    }
    return ''
}

function Write-SettingsIfMissing {
    $settingsPath = Join-Path $dist 'settings.json'
    if (Test-Path $settingsPath) { return }
    $repo = Find-RepoPath
    $json = @{
        RepoPath         = $repo
        Host             = '127.0.0.1'
        Port             = 3080
        StopServerOnExit = $true
        ShortcutPrompted = $false
    } | ConvertTo-Json -Compress
    Set-Content -Path $settingsPath -Value $json -Encoding UTF8
    Write-Host "Wrote $settingsPath (repo: $repo)" -ForegroundColor DarkGray
}

New-Item -ItemType Directory -Force -Path $dist, $lib | Out-Null

Ensure-WebView2Libs

if (-not $SkipBuild) {
    $csc = Find-Csc
    Write-Host "Compiling with $csc"
    $fw = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
    $refs = @(
        (Join-Path $fw 'System.dll'),
        (Join-Path $fw 'System.Core.dll'),
        (Join-Path $fw 'System.Drawing.dll'),
        (Join-Path $fw 'System.Windows.Forms.dll'),
        (Join-Path $fw 'System.Web.Extensions.dll'),
        (Join-Path $fw 'System.Xml.dll'),
        (Join-Path $lib 'Microsoft.Web.WebView2.Core.dll'),
        (Join-Path $lib 'Microsoft.Web.WebView2.WinForms.dll')
    ) | ForEach-Object { "-r:$_" }
    & $csc -nologo -target:winexe -platform:x64 -optimize+ -codepage:65001 "-win32icon:$icon" "-out:$exe" $src @refs
    if ($LASTEXITCODE -ne 0) { throw "compile failed (exit $LASTEXITCODE)" }
    Write-Host "Built $exe" -ForegroundColor Green
}

Copy-Item (Join-Path $lib 'Microsoft.Web.WebView2.Core.dll') $dist -Force
Copy-Item (Join-Path $lib 'Microsoft.Web.WebView2.WinForms.dll') $dist -Force
Copy-Item (Join-Path $lib 'WebView2Loader.dll') $dist -Force

Write-SettingsIfMissing

if (-not $NoShortcut) {
    Write-Host 'Creating desktop shortcut…'
    & $exe --create-shortcut
    if ($LASTEXITCODE -ne 0) { throw 'shortcut creation failed' }
    Write-Host 'Desktop shortcut created.' -ForegroundColor Green
}

Write-Host ''
Write-Host 'Cordis Desktop installed.' -ForegroundColor Cyan
Write-Host "  App:      $exe"
Write-Host "  Shortcut: $([Environment]::GetFolderPath('Desktop'))\Cordis Desktop.lnk"
Write-Host ''
Write-Host 'Double-click the desktop shortcut to open the DeepSeek Harness GUI.'
Write-Host 'First launch asks whether to keep the desktop shortcut; the app starts'
Write-Host 'the dsh web server automatically when it is not already running.'
