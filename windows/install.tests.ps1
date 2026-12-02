<#
.SYNOPSIS
  Runs install.ps1 end to end against stand-in exes, without touching the real Acapella.

.DESCRIPTION
  Every case runs a copy of install.ps1 with the app's name swapped for AcapellaInstallTest,
  which is what its process, folder, shortcut and registry key are all named from, and with
  LOCALAPPDATA and APPDATA pointing into a temp folder. It runs under Windows PowerShell
  because that is what Install.cmd uses.
#>
$ErrorActionPreference = 'Stop'
$testName = 'AcapellaInstallTest'
$root     = Join-Path ([IO.Path]::GetTempPath()) "acapella-install-tests-$PID"
$source   = Get-Content (Join-Path $PSScriptRoot 'install.ps1') -Raw
$copy     = $source -replace "(?m)^\`$name      = 'Acapella'", "`$name      = '$testName'"
if ($copy -eq $source) { throw 'install.ps1 no longer names the app where this test expects, so it would hit the real Acapella' }

$failed = 0
function Assert-That([string]$what, [bool]$ok, [string]$detail) {
    if ($ok) { Write-Host "  [ok] $what" }
    else { $script:failed++; Write-Host "  [FAIL] $what  $detail" }
}

function New-Exe([string]$path, [string]$version) {
    # Sleeps only when given an argument, so the copy install.ps1 launches exits at once.
    $cs = @"
using System.Reflection;
[assembly: AssemblyInformationalVersion("$version")]
public static class P { public static void Main(string[] a) { if (a.Length > 0) System.Threading.Thread.Sleep(60000); } }
"@
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $csFile = "$path.cs"
    Set-Content $csFile $cs
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe "/out:$path" $csFile | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "could not compile $path" }
    Remove-Item $csFile
}

# A repo with two commits in a line (old, new) and one off to the side of both.
function New-Repo([string]$dir) {
    New-Item -ItemType Directory -Force $dir | Out-Null
    $git = { & git -C $dir -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false @args | Out-Null
             if ($LASTEXITCODE -ne 0) { throw "git $args failed" } }
    & $git init -q -b main
    & $git commit -q --allow-empty -m base
    & $git commit -q --allow-empty -m old
    $old = (& git -C $dir rev-parse HEAD).Trim()
    & $git commit -q --allow-empty -m new
    $new = (& git -C $dir rev-parse HEAD).Trim()
    & $git checkout -q -b side 'HEAD~2'
    & $git commit -q --allow-empty -m side
    $side = (& git -C $dir rev-parse HEAD).Trim()
    @{ old = $old; new = $new; side = $side; unknown = 'deadbeef' * 5 }
}

function Invoke-Case {
    param([string]$Name, [string]$Dist, [string]$Installed, [int]$DistAgeDays, [switch]$NoGit, [switch]$KeepRunning, [string[]]$InstallArgs = @())
    $dir    = Join-Path $root ([guid]::NewGuid().ToString('N').Substring(0, 8))
    $repo   = Join-Path $dir 'repo'
    $c      = New-Repo (Join-Path $dir $(if ($NoGit) { 'elsewhere' } else { 'repo' }))
    $win    = Join-Path $repo 'windows'
    $local  = Join-Path $dir 'local'
    $exe    = Join-Path $local "Programs\$testName\Acapella.exe"
    $stamp  = { param($k) if ($k -eq 'none') { '1.0.0' } else { "1.0.0+$($c[$k])" } }
    New-Exe (Join-Path $win 'dist\Acapella.exe') (& $stamp $Dist)
    (Get-Item (Join-Path $win 'dist\Acapella.exe')).LastWriteTime = (Get-Date).AddDays(-$DistAgeDays)
    if ($Installed) {
        New-Exe $exe (& $stamp $Installed)
        (Get-Item $exe).LastWriteTime = (Get-Date).AddDays(-5)
    }
    Set-Content (Join-Path $win 'install.ps1') $copy
    $running = $null
    if ($KeepRunning) {
        $runExe = Join-Path $dir "$testName.exe"
        Copy-Item $exe $runExe
        $running = Start-Process $runExe -ArgumentList wait -PassThru
    }
    $saved = $env:LOCALAPPDATA, $env:APPDATA
    try {
        $env:LOCALAPPDATA = $local
        $env:APPDATA      = Join-Path $dir 'roaming'
        New-Item -ItemType Directory -Force $local, (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs') | Out-Null
        $out  = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $win 'install.ps1') @InstallArgs 2>&1 | Out-String
        $code = $LASTEXITCODE
    } finally { $env:LOCALAPPDATA, $env:APPDATA = $saved }
    $alive = $running -and -not $running.HasExited
    if ($alive) { $running.Kill(); $running.WaitForExit() }
    $now = if (Test-Path $exe) { (Get-Item $exe).VersionInfo.ProductVersion.Trim() } else { '' }
    Write-Host $Name
    @{ Code = $code; Out = $out; Alive = $alive; IsDist = $now -eq (& $stamp $Dist); IsInstalled = $Installed -and $now -eq (& $stamp $Installed) }
}

try {
    $r = Invoke-Case 'an older commit over a newer one' -Dist old -Installed new -DistAgeDays 0 -KeepRunning
    Assert-That 'is refused' ($r.Code -ne 0) $r.Out
    Assert-That 'leaves the newer build in place' $r.IsInstalled $r.Out
    Assert-That 'leaves the running app alone' $r.Alive $r.Out
    Assert-That 'says how to go ahead anyway' ($r.Out -match '-AllowOlder') $r.Out

    $r = Invoke-Case 'an older commit with -AllowOlder' -Dist old -Installed new -DistAgeDays 9 -InstallArgs '-AllowOlder'
    Assert-That 'is installed' ($r.Code -eq 0 -and $r.IsDist) $r.Out

    $r = Invoke-Case 'a newer commit over an older one, stopping the running app' -Dist new -Installed old -DistAgeDays 9 -KeepRunning
    Assert-That 'is installed' ($r.Code -eq 0 -and $r.IsDist) $r.Out
    Assert-That 'stops the running app' (-not $r.Alive) $r.Out

    $r = Invoke-Case 'the same commit again' -Dist new -Installed new -DistAgeDays 9
    Assert-That 'is installed' ($r.Code -eq 0) $r.Out

    $r = Invoke-Case 'a first install' -Dist old -Installed '' -DistAgeDays 9
    Assert-That 'is installed' ($r.Code -eq 0 -and $r.IsDist) $r.Out

    $r = Invoke-Case 'a side branch built before the installed build' -Dist side -Installed new -DistAgeDays 9
    Assert-That 'is refused' ($r.Code -ne 0 -and $r.IsInstalled) $r.Out

    $r = Invoke-Case 'a side branch built after the installed build' -Dist side -Installed new -DistAgeDays 0
    Assert-That 'is installed' ($r.Code -eq 0 -and $r.IsDist) $r.Out

    $r = Invoke-Case 'an installed commit this checkout has never fetched, older dist' -Dist new -Installed unknown -DistAgeDays 9
    Assert-That 'is refused' ($r.Code -ne 0 -and $r.IsInstalled) $r.Out

    $r = Invoke-Case 'a download with no git, newer than the installed build' -Dist new -Installed old -DistAgeDays 0 -NoGit
    Assert-That 'is installed' ($r.Code -eq 0 -and $r.IsDist) $r.Out

    $r = Invoke-Case 'a download with no git, older than the installed build' -Dist old -Installed new -DistAgeDays 9 -NoGit
    Assert-That 'is refused' ($r.Code -ne 0 -and $r.IsInstalled) $r.Out

    $r = Invoke-Case 'a build with no commit stamp, newer than the installed build' -Dist none -Installed new -DistAgeDays 0
    Assert-That 'is installed' ($r.Code -eq 0 -and $r.IsDist) $r.Out
} finally {
    Get-Process -Name $testName -ErrorAction SilentlyContinue | Stop-Process -Force
    Remove-Item "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$testName" -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failed) { throw "$failed failed" }
Write-Host 'install tests: PASS'
