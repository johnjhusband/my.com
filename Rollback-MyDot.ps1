<#
.SYNOPSIS
  Manual rollback for myDot. Works even when the app does not start.
.DESCRIPTION
  Lists the known-good app versions kept in data\updates\known-good and restores one.
  Only the app folder and the update records under data\updates are changed; conversation,
  listening logs and keys in data\ are never touched.
  Run with no arguments for an interactive menu (or double-click Rollback-MyDot.cmd).
.EXAMPLE
  .\Rollback-MyDot.ps1 -List
  .\Rollback-MyDot.ps1 -Latest           # restore the newest known-good version that is not the current one
  .\Rollback-MyDot.ps1 -Version 0.14.0
  .\Rollback-MyDot.ps1 -Unblock 0.15.1   # allow a previously blocked version to be installed again
#>
param(
    [string]$Root = $PSScriptRoot,
    [switch]$List,
    [switch]$Latest,
    [string]$Version,
    [string]$Unblock,
    [switch]$NoLaunch,
    [int]$TargetPid = 0
)
$ErrorActionPreference = 'Stop'
$Root = [IO.Path]::GetFullPath($Root)
. (Join-Path $Root 'runtime\rollback-lib.ps1')

function Show-List {
    $entries = @(Get-KnownGood $Root)
    $current = Get-InstalledVersion $Root
    $blocked = @(Get-BlockedVersions $Root)
    Write-Host "Installed version: $(if ($current) { $current } else { 'unknown' })"
    if ($blocked.Count) { Write-Host ('Blocked versions: ' + (($blocked | ForEach-Object { $_.version }) -join ', ')) }
    if (-not $entries.Count) { Write-Host 'No known-good versions are saved yet (one is kept each time an update installs).'; return }
    Write-Host 'Known-good versions (newest first):'
    for ($i = 0; $i -lt $entries.Count; $i++) {
        $e = $entries[$i]
        $saved = [DateTimeOffset]::Parse($e.savedAt).ToLocalTime().ToString('yyyy-MM-dd HH:mm')
        Write-Host ('  [{0}] v{1}   saved {2}   {3}' -f ($i + 1), $e.version, $saved, $(if ($e.verified) { 'verified healthy' } else { 'not verified' }))
    }
}

if ($Unblock) { Remove-BlockedVersion $Root $Unblock; Write-Host "Version $Unblock can be installed again."; return }
if ($List) { Show-List; return }

$entries = @(Get-KnownGood $Root)
$current = Get-InstalledVersion $Root
$target = $null
if ($Version) { $target = $entries | Where-Object { $_.version -eq $Version } | Select-Object -First 1 }
elseif ($Latest) { $target = Select-KnownGood $Root -ExcludeVersion $current }
else {
    Show-List
    if (-not $entries.Count) { return }
    $pick = Read-Host 'Number to restore (Enter to cancel)'
    $index = 0
    if ([int]::TryParse($pick, [ref]$index) -and $index -ge 1 -and $index -le $entries.Count) { $target = $entries[$index - 1] }
}
if (-not $target) { Write-Host 'Nothing restored.'; exit 1 }
$appExe = Join-Path $Root 'app\myDot.exe'
$running = @(Get-Process -Name myDot -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $appExe })
if ($TargetPid -gt 0) {
    $waiting = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if ($waiting -and -not $waiting.WaitForExit(120000)) { throw 'myDot did not close; nothing was restored.' }
}
elseif ($running.Count) {
    Write-Host 'Closing the running myDot (unfinished work resumes when it reopens)...'
    foreach ($p in $running) {
        $null = $p.CloseMainWindow()
        if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force; $p.WaitForExit(15000) | Out-Null }
    }
}

$reason = 'manual rollback'
$launch = if ($NoLaunch) { $null } else { { Start-MyDotApp $Root } }
$bad = if ($current -and $current -ne $target.version) { $current } else { '' }
$result = Invoke-Rollback -Root $Root -BadVersion $bad -Reason $reason -TargetVersion $target.version -Launch $launch
Write-Host $result.text
if (-not $result.rolledBack) { exit 1 }
if (-not $NoLaunch) { Write-Host "myDot v$($result.version) is starting." }
