<#
Builds AirplayFox and installs it for the current user, set to start when you sign in to Windows.

  powershell -ExecutionPolicy Bypass -File tools\install.ps1              install, or update an existing install
  powershell -ExecutionPolicy Bypass -File tools\install.ps1 -NoStartup   install, but don't start at sign-in
  powershell -ExecutionPolicy Bypass -File tools\install.ps1 -Uninstall   remove the app and its shortcuts (keeps settings)
#>
param([switch]$NoStartup, [switch]$Uninstall)
$ErrorActionPreference = 'Stop'

$repo = Split-Path $PSScriptRoot -Parent
$dest = Join-Path $env:LOCALAPPDATA 'Programs\AirplayFox'
$exe = Join-Path $dest 'AirplayFox.exe'
$menuLink = Join-Path ([Environment]::GetFolderPath('Programs')) 'AirplayFox.lnk'
$startupLink = Join-Path ([Environment]::GetFolderPath('Startup')) 'AirplayFox.lnk'

function Stop-InstalledCopy {
    # Only the installed copy: one started from another folder is left alone.
    $running = @(Get-Process AirplayFox -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
    if ($running.Count -gt 0) {
        $running | Stop-Process -Force
        $running | Wait-Process -Timeout 10
    }
}

function New-AppShortcut([string]$Path) {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($Path)
    $link.TargetPath = $exe
    $link.WorkingDirectory = $dest
    $link.Description = 'Stream this PC''s audio to an AirPlay speaker'
    $link.Save()
}

if ($Uninstall) {
    Stop-InstalledCopy
    foreach ($link in $menuLink, $startupLink) { if (Test-Path $link) { Remove-Item $link } }
    if (Test-Path $exe) { Remove-Item $dest -Recurse -Force }
    Write-Host "AirplayFox removed. Settings and log are still in $env:APPDATA\AirplayFox"
    return
}

# Build to a staging folder first, so a failed build never touches a working install.
$staging = Join-Path $repo 'dist\install'
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
dotnet publish (Join-Path $repo 'src\AirplayFox') -c Release -o $staging --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "build failed (exit code $LASTEXITCODE); nothing was installed" }

Stop-InstalledCopy
New-Item -ItemType Directory -Force $dest | Out-Null
# Windows can hold the old exe for a moment after the process exits, so retry the copy briefly.
for ($attempt = 1; ; $attempt++) {
    try { Copy-Item (Join-Path $staging '*') $dest -Recurse -Force -ErrorAction Stop; break }
    catch {
        if ($attempt -ge 10) { throw "could not replace the installed files: $($_.Exception.Message)" }
        Start-Sleep -Milliseconds 500
    }
}

New-AppShortcut $menuLink
if ($NoStartup) { if (Test-Path $startupLink) { Remove-Item $startupLink } }
else { New-AppShortcut $startupLink }

Write-Host "Installed to $dest"
Write-Host "Start at sign-in: $(if ($NoStartup) { 'off' } else { 'on' })"
Start-Process $exe -WorkingDirectory $dest
Write-Host 'AirplayFox is running: look for the fox in the system tray.'
Write-Host 'If Windows Firewall asks, allow it on Private networks.'
