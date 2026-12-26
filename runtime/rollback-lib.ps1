# Rollback safety net shared by apply-update.ps1 (installer/watchdog) and Rollback-MyDot.ps1 (manual).
# Lives outside the app folder on purpose so a broken new build cannot take it down.
# It only reads/writes data\updates (update records), the app folder, and data\last-version.txt (an update record).
$script:MinNoticeVersion = [version]'0.15.1'   # first build that shows the rollback notice itself
$script:MinHealthMarkerVersion = [version]'0.15.1'   # first build that writes data\updates\healthy.json

function Get-UpdatesDir([string]$Root) { Join-Path $Root 'data\updates' }
function Get-KnownGoodDir([string]$Root) { Join-Path (Get-UpdatesDir $Root) 'known-good' }

function Read-Json([string]$Path) {
    try { if (Test-Path -LiteralPath $Path) { return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json } } catch {}
    return $null
}
function Write-Json([string]$Path, $Value) {
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $tmp = "$Path.tmp"
    $Value | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $tmp -Encoding UTF8
    Move-Item -LiteralPath $tmp -Destination $Path -Force
}
function ConvertTo-VersionObject([string]$Text) {
    $v = $null
    if ($Text -and [version]::TryParse(($Text -replace '[-+].*$', ''), [ref]$v)) { return $v }
    return $null
}
function ConvertTo-UtcDate($Value) {
    if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
    $parsed = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal, [ref]$parsed)) { return $parsed.UtcDateTime }
    return $null
}
function Get-FileSha256([string]$Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    $stream = [IO.File]::OpenRead($Path)
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
    finally { $stream.Dispose(); $sha.Dispose() }
}
function Get-DirectoryFiles([string]$Directory) {
    $base = [IO.Path]::GetFullPath($Directory)
    foreach ($path in [IO.Directory]::EnumerateFiles($base, '*', [IO.SearchOption]::AllDirectories)) {
        [pscustomobject]@{ path = $path.Substring($base.Length).TrimStart('\'); sha256 = (Get-FileSha256 $path) }
    }
}

# ---- blocked versions -------------------------------------------------------------------------
function Get-BlockedVersions([string]$Root) {
    $doc = Read-Json (Join-Path (Get-UpdatesDir $Root) 'blocked-versions.json')
    if ($doc -and $doc.versions) { return @($doc.versions) }
    return @()
}
function Test-VersionBlocked([string]$Root, [string]$Version) {
    return [bool](Get-BlockedVersions $Root | Where-Object { $_.version -eq $Version })
}
function Add-BlockedVersion([string]$Root, [string]$Version, [string]$Reason) {
    $kept = @(Get-BlockedVersions $Root | Where-Object { $_.version -ne $Version })
    $kept += [pscustomobject]@{ version = $Version; reason = $Reason; blockedAt = [DateTimeOffset]::UtcNow.ToString('o') }
    Write-Json (Join-Path (Get-UpdatesDir $Root) 'blocked-versions.json') @{ versions = $kept }
}
function Remove-BlockedVersion([string]$Root, [string]$Version) {
    $kept = @(Get-BlockedVersions $Root | Where-Object { $_.version -ne $Version })
    Write-Json (Join-Path (Get-UpdatesDir $Root) 'blocked-versions.json') @{ versions = $kept }
}

# ---- known-good copies ------------------------------------------------------------------------
function Get-KnownGood([string]$Root) {
    $dir = Get-KnownGoodDir $Root
    if (-not (Test-Path -LiteralPath $dir)) { return @() }
    $entries = foreach ($meta in Get-ChildItem -LiteralPath $dir -Filter '*.json' -File) {
        $doc = Read-Json $meta.FullName
        $folder = Join-Path $dir $meta.BaseName
        if ($doc -and $doc.version -and (Test-Path -LiteralPath $folder -PathType Container)) {
            [pscustomobject]@{ name = $meta.BaseName; version = [string]$doc.version; savedAt = [string]$doc.savedAt
                verified = [bool]$doc.verified; folder = $folder; meta = $meta.FullName; files = @($doc.files) }
        }
    }
    return @($entries | Sort-Object { [DateTimeOffset]::Parse($_.savedAt) } -Descending)
}
function Remove-KnownGoodEntry($Entry) {
    if (Test-Path -LiteralPath $Entry.folder) { [IO.Directory]::Delete($Entry.folder, $true) }
    if (Test-Path -LiteralPath $Entry.meta) { Remove-Item -LiteralPath $Entry.meta -Force }
}
# Keeps a finished copy of an app folder. -Move relocates it (same volume, instant); otherwise it is copied.
function Save-KnownGood([string]$Root, [string]$Source, [string]$Version, [bool]$Verified, [bool]$Move, [int]$Keep = 3) {
    $dir = Get-KnownGoodDir $Root
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $stamp = [DateTimeOffset]::UtcNow
    $name = 'v' + $Version + '-' + $stamp.ToString('yyyyMMddTHHmmssfff') + 'Z'
    $target = Join-Path $dir $name
    $files = @(Get-DirectoryFiles $Source)
    if ($Move) { [IO.Directory]::Move($Source, $target) }
    else { New-Item -ItemType Directory -Path $target -Force | Out-Null; Copy-Item -Path (Join-Path $Source '*') -Destination $target -Recurse -Force }
    Write-Json (Join-Path $dir "$name.json") ([pscustomobject]@{ version = $Version; savedAt = $stamp.ToString('o'); verified = $Verified; files = $files })
    foreach ($old in @(Get-KnownGood $Root | Where-Object { $_.version -eq $Version -and $_.name -ne $name })) { Remove-KnownGoodEntry $old }
    foreach ($old in @(Get-KnownGood $Root | Select-Object -Skip $Keep)) { Remove-KnownGoodEntry $old }
    return $name
}
function Select-KnownGood([string]$Root, [string]$ExcludeVersion = '', [string]$Version = '') {
    $all = @(Get-KnownGood $Root)
    if ($Version) { return $all | Where-Object { $_.version -eq $Version } | Select-Object -First 1 }
    $candidates = @($all | Where-Object { $_.version -ne $ExcludeVersion })
    $best = $candidates | Where-Object { $_.verified } | Select-Object -First 1
    if ($best) { return $best }
    return $candidates | Select-Object -First 1
}
# Copies the known-good version into place and verifies it; the known-good copy itself is never consumed.
function Restore-KnownGood([string]$Root, $Entry) {
    $updates = Get-UpdatesDir $Root
    $app = Join-Path $Root 'app'
    foreach ($file in $Entry.files) {
        $path = Join-Path $Entry.folder $file.path
        if (-not (Test-Path -LiteralPath $path) -or (Get-FileSha256 $path) -ne $file.sha256) {
            throw "Known-good copy v$($Entry.version) is damaged ($($file.path)); it was not restored."
        }
    }
    $temp = Join-Path $updates ('restore-' + [Guid]::NewGuid())
    New-Item -ItemType Directory -Path $temp -Force | Out-Null
    $failedDir = $null
    try {
        Copy-Item -Path (Join-Path $Entry.folder '*') -Destination $temp -Recurse -Force
        if (-not (Test-Path -LiteralPath (Join-Path $temp 'myDot.exe'))) { throw "Known-good copy v$($Entry.version) has no myDot.exe." }
        if (Test-Path -LiteralPath $app) {
            $failedDir = Join-Path $updates ('failed-' + [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmss'))
            [IO.Directory]::Move($app, $failedDir)
        }
        try { [IO.Directory]::Move($temp, $app) }
        catch { if ($failedDir) { [IO.Directory]::Move($failedDir, $app); $failedDir = $null }; throw }
    }
    finally { if (Test-Path -LiteralPath $temp) { [IO.Directory]::Delete($temp, $true) } }
    Write-Json (Join-Path $updates 'installed-files.json') ([pscustomobject]@{ version = $Entry.version; files = @($Entry.files) })
    # Keep only the most recent failed build for diagnosis.
    foreach ($old in @(Get-ChildItem -LiteralPath $updates -Directory -Filter 'failed-*' | Sort-Object Name -Descending | Select-Object -Skip 1)) {
        try { [IO.Directory]::Delete($old.FullName, $true) } catch {}
    }
    # Records which version is running so the restored app does not announce a bogus "Updated to".
    try { Set-Content -LiteralPath (Join-Path $Root 'data\last-version.txt') -Value $Entry.version -Encoding ASCII } catch {}
}

function Write-RollbackNotice([string]$Root, [string]$FailedVersion, [string]$RestoredVersion, [string]$Reason) {
    $text = if ($Reason -eq 'manual rollback') { "Rolled back to v$RestoredVersion by request." + $(if ($FailedVersion) { " v$FailedVersion is blocked from automatic reinstall." } else { '' }) }
            elseif ($FailedVersion) { "Update to v$FailedVersion failed: $Reason. v$RestoredVersion is back and v$FailedVersion is blocked from automatic reinstall." }
            else { "Rolled back to v${RestoredVersion}: $Reason." }
    Write-Json (Join-Path (Get-UpdatesDir $Root) 'rollback-notice.json') ([pscustomobject]@{
        text = $text; failedVersion = $FailedVersion; restoredVersion = $RestoredVersion; reason = $Reason; at = [DateTimeOffset]::UtcNow.ToString('o') })
    return $text
}
# Old builds cannot display the notice, so a single message box tells the user instead.
function Show-LegacyNotice([string]$Text) {
    try {
        $escaped = $Text.Replace("'", "''")
        Start-Process powershell.exe -WindowStyle Hidden -ArgumentList @('-NoProfile', '-Command',
            "Add-Type -AssemblyName System.Windows.Forms; [void][Windows.Forms.MessageBox]::Show('$escaped','myDot rollback')") | Out-Null
    } catch {}
}

function Get-InstalledVersion([string]$Root) {
    $inventory = Read-Json (Join-Path (Get-UpdatesDir $Root) 'installed-files.json')
    if ($inventory -and $inventory.version) { return [string]$inventory.version }
    $exe = Join-Path $Root 'app\myDot.exe'
    if (Test-Path -LiteralPath $exe) { return (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -replace '[-+].*$', '' }
    return ''
}
function Test-AppHealthy([string]$Root, [int]$ProcessId, [string]$Version) {
    $marker = Read-Json (Join-Path (Get-UpdatesDir $Root) 'healthy.json')
    if ($marker -and $marker.pid -eq $ProcessId -and $marker.version -eq $Version) { return $true }
    # Builds older than the marker report readiness only through app-status.json.
    $v = ConvertTo-VersionObject $Version
    if ($v -and $v -ge $script:MinHealthMarkerVersion) { return $false }
    $status = Read-Json (Join-Path $Root 'data\app-status.json')
    return [bool]($status -and $status.pid -eq $ProcessId -and $status.version -eq $Version -and $status.runtimeReady -and
        $status.listening -and -not $status.microphoneOpen)
}

# Stops a bad build (by its own process id), restores a known-good one, blocks the bad version and writes the notice.
function Invoke-Rollback([string]$Root, [string]$BadVersion, [string]$Reason, [int]$BadProcessId = 0, [string]$TargetVersion = '', [scriptblock]$Launch = $null, [bool]$Ui = $true) {
    if ($BadProcessId -gt 0) {
        $bad = Get-Process -Id $BadProcessId -ErrorAction SilentlyContinue
        if ($bad) { try { Stop-Process -Id $BadProcessId -Force; $bad.WaitForExit(15000) | Out-Null } catch {} }
    }
    $entry = Select-KnownGood $Root -ExcludeVersion $BadVersion -Version $TargetVersion
    if (-not $entry) {
        $text = if ($BadVersion) { "Update to v$BadVersion failed: $Reason. No known-good version is available to restore." } else { "Rollback failed: no known-good version is available." }
        Write-Json (Join-Path (Get-UpdatesDir $Root) 'rollback-notice.json') ([pscustomobject]@{ text = $text; failedVersion = $BadVersion; restoredVersion = ''; reason = $Reason; at = [DateTimeOffset]::UtcNow.ToString('o') })
        return [pscustomobject]@{ rolledBack = $false; text = $text; version = '' }
    }
    Restore-KnownGood $Root $entry
    if ($BadVersion) { Add-BlockedVersion $Root $BadVersion $Reason }
    $text = Write-RollbackNotice $Root $BadVersion $entry.version $Reason
    $restored = ConvertTo-VersionObject $entry.version
    if ($Ui -and (-not $restored -or $restored -lt $script:MinNoticeVersion)) { Show-LegacyNotice $text }
    if ($Launch) { & $Launch | Out-Null }
    return [pscustomobject]@{ rolledBack = $true; text = $text; version = $entry.version }
}

function Start-MyDotApp([string]$Root) {
    Start-Process -FilePath (Join-Path $Root 'app\myDot.exe') -ArgumentList @('--root', ('"' + $Root + '"')) -PassThru
}

# Watches a freshly installed build. Returns 'stable', 'user-exit' or 'rolled-back' (plus details).
# Launch: scriptblock returning the started process. Seconds parameters exist so self-tests can run quickly.
function Watch-Update([string]$Root, [string]$Version, [scriptblock]$Launch, [int]$HealthSeconds = 120, [int]$MonitorSeconds = 300,
                      [int]$CrashWindowSeconds = 300, [int]$MaxCrashes = 3, [int]$HangSeconds = 60, [int]$PollMs = 500, [bool]$Ui = $true) {
    $updates = Get-UpdatesDir $Root
    $started = [DateTime]::UtcNow
    $crashes = New-Object System.Collections.Generic.List[DateTime]
    $roll = {
        param($why, $processId)
        $result = Invoke-Rollback -Root $Root -BadVersion $Version -Reason $why -BadProcessId $processId -Launch $Launch -Ui $Ui
        $state = if ($result.rolledBack) { 'rolled-back' } else { 'failed' }
        Write-Json (Join-Path $updates 'status.json') @{ state = $state; failedVersion = $Version; restoredVersion = $result.version; error = $why; text = $result.text; checkedAt = [DateTimeOffset]::UtcNow.ToString('o') }
        return [pscustomobject]@{ result = $state; text = $result.text; version = $result.version }
    }
    while ($true) {
        $proc = & $Launch
        $deadline = [DateTime]::UtcNow.AddSeconds($HealthSeconds)
        $healthy = $false
        while (-not $healthy) {
            Start-Sleep -Milliseconds $PollMs
            if (Test-AppHealthy $Root $proc.Id $Version) { $healthy = $true; break }
            # The app reports a hard supervisor-model failure (account/model unavailable) at once; waiting out the timeout would only delay the restore.
            $failure = Read-Json (Join-Path $updates 'health-failure.json')
            if ($failure -and $failure.version -eq $Version) { return & $roll "the supervisor model was unavailable on first start ($($failure.code): $($failure.message))" $proc.Id }
            $proc.Refresh()
            if ($proc.HasExited) { return & $roll "it exited (code $($proc.ExitCode)) before reporting healthy" 0 }
            if ([DateTime]::UtcNow -ge $deadline) { return & $roll "it did not report healthy (UI, supervisor runtime, listening state) within $HealthSeconds s" $proc.Id }
        }
        Write-Json (Join-Path $updates 'status.json') @{ state = 'installed'; version = $Version; pid = $proc.Id; checkedAt = [DateTimeOffset]::UtcNow.ToString('o') }
        $lastTick = [DateTime]::UtcNow
        $staleSince = $null
        while ($true) {
            Start-Sleep -Milliseconds $PollMs
            $now = [DateTime]::UtcNow
            $continuous = ($now - $lastTick).TotalSeconds -lt 10   # a sleeping laptop must not look like a hang
            $lastTick = $now
            $proc.Refresh()
            $crashed = $false
            if ($proc.HasExited) {
                if ($proc.ExitCode -eq 0) { return [pscustomobject]@{ result = 'user-exit'; text = ''; version = $Version } }
                $crashed = $true
            }
            elseif ($now -ge $started.AddSeconds($MonitorSeconds)) { return [pscustomobject]@{ result = 'stable'; text = ''; version = $Version } }
            else {
                $status = Read-Json (Join-Path $Root 'data\app-status.json')
                $stamp = if ($status -and $status.pid -eq $proc.Id) { ConvertTo-UtcDate $status.timestamp } else { $null }
                if ($stamp -and ($now - $stamp).TotalSeconds -gt $HangSeconds -and $continuous) {
                    if (-not $staleSince) { $staleSince = $now }
                    if (($now - $staleSince).TotalSeconds -ge 5) { try { Stop-Process -Id $proc.Id -Force; $proc.WaitForExit(15000) | Out-Null } catch {}; $crashed = $true }
                }
                else { $staleSince = $null }
            }
            if ($crashed) {
                $crashes.Add($now)
                $recent = @($crashes | Where-Object { ($now - $_).TotalSeconds -le $CrashWindowSeconds })
                if ($recent.Count -ge $MaxCrashes) {
                    return & $roll "it crashed or hung $($recent.Count) times within $([int]($CrashWindowSeconds / 60)) minutes" 0
                }
                Remove-Item -LiteralPath (Join-Path $updates 'healthy.json') -Force -ErrorAction SilentlyContinue
                break   # relaunch the same version; it must report healthy again
            }
        }
    }
}
