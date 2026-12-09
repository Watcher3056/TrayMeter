# Builds TrayMeter with the C# compiler that ships with Windows (.NET Framework 4.x): nothing to install.
#   build\TrayMeter.exe        the app
#   dist\TrayMeter.exe         portable copy
#   dist\TrayMeter-Setup.exe   installer for Windows 10 / 11 (per-user, no admin rights), made with Inno Setup
# -Art also redraws the README pictures in docs\ (demo data).
param([switch]$Art)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
if (-not (Test-Path "$fw\csc.exe")) { $fw = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319" }
$csc = "$fw\csc.exe"
$wpf = "$fw\WPF"
$common = @('/nologo', '/target:winexe', '/codepage:65001', '/optimize+',
            '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
            "/r:$wpf\UIAutomationClient.dll", "/r:$wpf\UIAutomationTypes.dll", "/r:$wpf\WindowsBase.dll")
$src = Get-ChildItem src\*.cs | ForEach-Object { $_.FullName }
New-Item -ItemType Directory -Force build, dist | Out-Null

# If this very build is running, close it first (only one TrayMeter runs at a time).
$out = Join-Path $PSScriptRoot 'build\TrayMeter.exe'
if (Get-Process TrayMeter -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $out }) {
    Start-Process -Wait $out --exit; Start-Sleep -Milliseconds 1500
}

# Pass 1 without an icon; it draws the icon; pass 2 with it.
& $csc @common '/out:build\TrayMeter.exe' $src
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
Start-Process -Wait -FilePath $out -ArgumentList '--ico', "$PSScriptRoot\build\TrayMeter.ico"
& $csc @common '/win32icon:build\TrayMeter.ico' '/out:build\TrayMeter.exe' $src
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

Copy-Item build\TrayMeter.exe dist\TrayMeter.exe -Force

# The installer: Inno Setup, when it is installed (the release builds on GitHub always have it).
$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (Test-Path $iscc) {
    & $iscc /Q installer\TrayMeter.iss
    if ($LASTEXITCODE -ne 0) { throw 'installer build failed' }
    'Built: dist\TrayMeter.exe (portable), dist\TrayMeter-Setup.exe (installer)'
} else {
    'Built: dist\TrayMeter.exe (portable). Install Inno Setup 6 to also build the installer.'
}

if ($Art) { Start-Process -Wait -FilePath $out -ArgumentList '--art', "$PSScriptRoot\docs" }
