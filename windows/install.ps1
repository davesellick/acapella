<#
.SYNOPSIS
  Installs Acapella for the current user. No administrator rights needed.

.DESCRIPTION
  Copies windows/dist (from publish.ps1) to %LOCALAPPDATA%\Programs\Acapella, creates a Start
  menu shortcut, registers an entry in Settings -> Apps so it can be uninstalled normally,
  and launches it.

  Why per-user and not Program Files: the model download and the log live under
  %LOCALAPPDATA% either way, the keyboard hook needs no elevation, and a per-user install
  never triggers UAC. Run with -Uninstall to remove everything but the model and history.

  Refuses to replace a newer build with an older one. dist is not tracked by git, so a
  checkout can hold a build weeks behind its code; on 27/11/2026 one from October was put
  back that way and ran unnoticed for five days.

.PARAMETER Uninstall
  Removes the program folder, the shortcut and the Apps entry. Keeps %LOCALAPPDATA%\Murmur.

.PARAMETER AllowOlder
  Installs dist even when it is older than the installed build.
#>
param([switch]$Uninstall, [switch]$AllowOlder)
$ErrorActionPreference = 'Stop'

$name      = 'Acapella'
$target    = Join-Path $env:LOCALAPPDATA "Programs\$name"
$startMenu = Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\$name.lnk"
$uninstKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$name"
$exe       = Join-Path $target 'Acapella.exe'

$dist = Join-Path $PSScriptRoot 'dist'
if (-not $Uninstall -and -not (Test-Path (Join-Path $dist 'Acapella.exe'))) {
    throw 'Extract the complete download first. Install.cmd, install.ps1 and dist must be in the same folder.'
}

# The commit a build was made from, or nothing for one that was not stamped.
function Get-BuildCommit([string]$path) {
    if ((Get-Item $path).VersionInfo.ProductVersion -match '\+([0-9a-f]{7,40})') { $Matches[1] }
}

# True when git here can say that $older comes before (or is) $newer.
function Test-Ancestor([string]$older, [string]$newer) {
    if (-not $older -or -not $newer -or -not (Get-Command git -ErrorAction SilentlyContinue)) { return $false }
    # Windows PowerShell turns git's stderr into a terminating error under Stop.
    $ErrorActionPreference = 'Continue'
    & git -C $PSScriptRoot merge-base --is-ancestor $older $newer 2>$null | Out-Null
    return $LASTEXITCODE -eq 0
}

# Commit order decides. Where it can't (a downloaded zip, a side branch, a commit this
# checkout has never fetched) the time each exe was built does.
function Test-OlderBuild([string]$candidate, [string]$current) {
    $from = Get-BuildCommit $current
    $to   = Get-BuildCommit $candidate
    if ($from -and $from -eq $to)   { return $false }
    if (Test-Ancestor $from $to)    { return $false }
    if (Test-Ancestor $to $from)    { return $true }
    return (Get-Item $candidate).LastWriteTime -lt (Get-Item $current).LastWriteTime
}

# Before anything is stopped or copied, so a refusal leaves the running app alone.
$distExe = Join-Path $dist 'Acapella.exe'
if (-not $Uninstall -and -not $AllowOlder -and (Test-Path $exe) -and (Test-OlderBuild $distExe $exe)) {
    $describe = { param($p) "$((Get-Item $p).VersionInfo.ProductVersion), built $((Get-Item $p).LastWriteTime.ToString('dd/MM/yyyy HH:mm'))" }
    throw ("The build in $dist is older than the one installed, so nothing was changed.`n" +
           "  installed: $(& $describe $exe)`n" +
           "  in dist:   $(& $describe $distExe)`n" +
           "Run publish.ps1 (or update.ps1) to build the current code first, or add -AllowOlder to go back on purpose.")
}

Get-Process -Name $name -ErrorAction SilentlyContinue | ForEach-Object {
    Stop-Process -Id $_.Id -Force
    if (-not $_.WaitForExit(5000)) { throw 'Acapella did not exit. Quit it and retry installation.' }
}

if ($Uninstall) {
    Remove-Item $target -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $startMenu -Force -ErrorAction SilentlyContinue
    Remove-Item $uninstKey -Recurse -Force -ErrorAction SilentlyContinue
    Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name $name -ErrorAction SilentlyContinue
    Write-Host "removed $name (model and history kept in $env:LOCALAPPDATA\Acapella)"
    return
}

$dist = Join-Path $PSScriptRoot 'dist'
if (-not (Test-Path (Join-Path $dist 'Acapella.exe'))) {
    throw "nothing to install - run publish.ps1 first"
}

New-Item -ItemType Directory -Force $target | Out-Null
Copy-Item (Join-Path $dist '*') $target -Recurse -Force

$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($startMenu)
$link.TargetPath = $exe
$link.WorkingDirectory = $target
$link.IconLocation = "$exe,0"
$link.Description = 'Push-to-talk dictation'
$link.Save()

$size = [math]::Round((Get-ChildItem $target -Recurse | Measure-Object Length -Sum).Sum / 1KB)
New-Item -Path $uninstKey -Force | Out-Null
Set-ItemProperty $uninstKey DisplayName $name
Set-ItemProperty $uninstKey DisplayIcon "$exe,0"
Set-ItemProperty $uninstKey DisplayVersion '1.0.0'
Set-ItemProperty $uninstKey Publisher 'Sidgrove'
Set-ItemProperty $uninstKey InstallLocation $target
Set-ItemProperty $uninstKey EstimatedSize ([int]$size) -Type DWord
Set-ItemProperty $uninstKey NoModify 1 -Type DWord
Set-ItemProperty $uninstKey NoRepair 1 -Type DWord
Set-ItemProperty $uninstKey UninstallString "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$target\install.ps1`" -Uninstall"
Copy-Item $PSCommandPath (Join-Path $target 'install.ps1') -Force

Start-Process $exe
Write-Host "installed to $target"
Write-Host "Start menu: $name   -   uninstall from Settings > Apps"
