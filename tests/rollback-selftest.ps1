# Synthetic rollback scenarios. No audio, no microphone, no real myDot: fake apps are tiny PowerShell processes.
param([string]$Repo = (Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference = 'Stop'
. (Join-Path $Repo 'runtime\rollback-lib.ps1')
$work = Join-Path ([IO.Path]::GetTempPath()) ('mydot-rollback-' + [Guid]::NewGuid())
$fake = Join-Path $work 'fake-app.ps1'
$global:procs = New-Object System.Collections.ArrayList
$failures = New-Object System.Collections.ArrayList
function Expect([bool]$Condition, [string]$What) {
    if ($Condition) { Write-Host "  ok   $What" } else { Write-Host "  FAIL $What"; [void]$failures.Add($What) }
}
New-Item -ItemType Directory -Path $work | Out-Null
@'
param([string]$Root, [string]$Version, [string]$Mode)
$data = Join-Path $Root 'data'
function Report {
    $stamp = [DateTimeOffset]::UtcNow.ToString('o')
    @{ pid = $PID; version = $Version; runtimeReady = $true; listening = 'Listening'; microphoneOpen = $false; timestamp = $stamp } | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $data 'app-status.json')
}
switch ($Mode) {
    'crash' { exit 3 }
    'hang' { Start-Sleep -Seconds 600 }
    'model-unavailable' {
        Report
        @{ version = $Version; code = 'model-unavailable'; message = 'Model is not available'; at = [DateTimeOffset]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'updates\health-failure.json')
        Start-Sleep -Seconds 600
    }
    'healthy' {
        Report
        @{ version = $Version; pid = $PID; at = [DateTimeOffset]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'updates\healthy.json')
        $end = [DateTime]::UtcNow.AddSeconds(120)
        while ([DateTime]::UtcNow -lt $end) { Report; Start-Sleep -Milliseconds 300 }
    }
    'crashloop' {
        Report
        @{ version = $Version; pid = $PID; at = [DateTimeOffset]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'updates\healthy.json')
        Start-Sleep -Milliseconds 800; exit 1
    }
    'user-exit' {
        Report
        @{ version = $Version; pid = $PID; at = [DateTimeOffset]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'updates\healthy.json')
        Start-Sleep -Milliseconds 800; exit 0
    }
}
'@ | Set-Content -LiteralPath $fake

function New-Root([string]$Name) {
    $root = Join-Path $work $Name
    New-Item -ItemType Directory -Path (Join-Path $root 'data\updates') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $root 'runtime') -Force | Out-Null
    Copy-Item (Join-Path $Repo 'runtime\rollback-lib.ps1') (Join-Path $root 'runtime')
    Copy-Item (Join-Path $Repo 'Rollback-MyDot.ps1') $root
    Set-Content (Join-Path $root 'data\conversation.json') 'SENTINEL conversation'
    Set-Content (Join-Path $root 'data\listening-log.txt') 'SENTINEL listening'
    Set-Content (Join-Path $root 'data\secret.key') 'SENTINEL key'
    return $root
}
function New-FakeApp([string]$Root, [string]$Version, [string]$Mode) {
    $app = Join-Path $Root 'app'
    if (Test-Path $app) { Remove-Item $app -Recurse -Force }
    New-Item -ItemType Directory -Path (Join-Path $app 'sub') -Force | Out-Null
    Set-Content (Join-Path $app 'myDot.exe') "exe $Version"
    Set-Content (Join-Path $app 'sub\lib.dll') "lib $Version"
    Set-Content (Join-Path $app 'version.txt') $Version
    Set-Content (Join-Path $app 'mode.txt') $Mode
    Write-Json (Join-Path $Root 'data\updates\installed-files.json') ([pscustomobject]@{ version = $Version; files = @(Get-DirectoryFiles $app) })
}
# Mirrors apply-update.ps1: keep the running app as known-good, then put the new one in place.
function Install-Fake([string]$Root, [string]$Previous, [string]$New, [string]$NewMode) {
    $retired = Join-Path $Root 'data\updates\retired-test'
    $liveApp = Join-Path $Root 'app'
    if (Test-Path $liveApp) { [IO.Directory]::Move($liveApp, $retired); Save-KnownGood $Root $retired $Previous $true $true | Out-Null }
    New-FakeApp $Root $New $NewMode
}
function New-Launcher([string]$Root) {
    $launch = {
        $version = (Get-Content (Join-Path $Root 'app\version.txt') -Raw).Trim()
        $mode = (Get-Content (Join-Path $Root 'app\mode.txt') -Raw).Trim()
        Add-Content (Join-Path $Root 'launches.log') "$version $mode"
        $p = Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList @('-NoProfile', '-File', $fake, '-Root', $Root, '-Version', $version, '-Mode', $mode)
        [void]$global:procs.Add($p.Id)
        $p
    }.GetNewClosure()
    return $launch
}
function Test-Sentinels([string]$Root) {
    (Get-Content (Join-Path $Root 'data\conversation.json') -Raw).Trim() -eq 'SENTINEL conversation' -and
    (Get-Content (Join-Path $Root 'data\listening-log.txt') -Raw).Trim() -eq 'SENTINEL listening' -and
    (Get-Content (Join-Path $Root 'data\secret.key') -Raw).Trim() -eq 'SENTINEL key'
}
function Watch([string]$Root, [string]$Version, [hashtable]$Extra = @{}) {
    $args2 = @{ Root = $Root; Version = $Version; Launch = (New-Launcher $Root); HealthSeconds = 6; MonitorSeconds = 5; PollMs = 200; Ui = $false }
    foreach ($k in $Extra.Keys) { $args2[$k] = $Extra[$k] }
    Watch-Update @args2
}
function Launched([string]$Root) { @(Get-Content (Join-Path $Root 'launches.log')) }

try {
    Write-Host 'Scenario 1: healthy install'
    $r = New-Root 'healthy'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'healthy'
    $out = Watch $r '0.16.1'
    Expect ($out.result -eq 'stable') "healthy build stays installed ($($out.result))"
    Expect (@(Get-KnownGood $r).Count -eq 1 -and (Get-KnownGood $r)[0].version -eq '0.16.0' -and (Get-KnownGood $r)[0].verified) 'previous version kept as verified known-good with version and timestamp'
    Expect (-not (Test-VersionBlocked $r '0.16.1')) 'healthy build is not blocked'
    Expect ((Get-Content (Join-Path $r 'app\version.txt') -Raw).Trim() -eq '0.16.1') 'new build is the installed app'
    Expect ((Read-Json (Join-Path $r 'data\updates\status.json')).state -eq 'installed') 'status records installed'

    Write-Host 'Scenario 2: crash on start'
    $r = New-Root 'crash'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'crash'
    $out = Watch $r '0.16.1'
    Expect ($out.result -eq 'rolled-back' -and $out.version -eq '0.16.0') 'crash before healthy rolls back'
    Expect ((Get-Content (Join-Path $r 'app\version.txt') -Raw).Trim() -eq '0.16.0') 'known-good app restored'
    Expect (Test-VersionBlocked $r '0.16.1') 'bad version blocked'
    $notice = Read-Json (Join-Path $r 'data\updates\rollback-notice.json')
    Expect ($notice.text -match '0\.16\.1' -and $notice.text -match '0\.16\.0' -and $notice.text -match 'exited' -and $notice.text -notmatch "`n") 'one-line notice names failed and restored versions and cause'
    Expect ((Launched $r)[-1] -eq '0.16.0 healthy') 'restored version relaunched'
    Expect ((Read-Json (Join-Path $r 'data\updates\installed-files.json')).version -eq '0.16.0') 'inventory matches restored app'
    Expect (@(Get-KnownGood $r).Count -eq 1) 'known-good copy survives the restore'
    Expect (Test-Sentinels $r) 'conversation, listening log and keys untouched'

    Write-Host 'Scenario 3: hang (never reports healthy)'
    $r = New-Root 'hang'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'hang'
    $before = $global:procs.Count
    $out = Watch $r '0.16.1' @{ HealthSeconds = 3 }
    Expect ($out.result -eq 'rolled-back' -and $out.text -match 'did not report healthy') 'hang rolls back with timeout reason'
    $hung = (Launched $r).Count
    Expect ($hung -eq 2) 'restored version launched once'
    Expect (-not (Get-Process -Id $global:procs[$before] -ErrorAction SilentlyContinue)) 'hung process was stopped'
    Expect (Test-Sentinels $r) 'data untouched after hang rollback'

    Write-Host 'Scenario 4: crash loop (3 crashes in 5 minutes)'
    $r = New-Root 'loop'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'crashloop'
    $out = Watch $r '0.16.1' @{ MonitorSeconds = 60 }
    Expect ($out.result -eq 'rolled-back' -and $out.text -match '3 times') "third crash rolls back ($($out.text))"
    Expect (@(Launched $r | Where-Object { $_ -eq '0.16.1 crashloop' }).Count -eq 3 -and (Launched $r)[-1] -eq '0.16.0 healthy') 'bad build ran three times, then known-good'
    Expect (Test-VersionBlocked $r '0.16.1') 'crash-looping version blocked'

    Write-Host 'Scenario 5: user exit is not a crash'
    $r = New-Root 'exit'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'user-exit'
    $out = Watch $r '0.16.1'
    Expect ($out.result -eq 'user-exit' -and -not (Test-VersionBlocked $r '0.16.1')) 'clean exit after healthy ends monitoring without rollback'

    Write-Host 'Scenario 6: retention keeps newest three, replacing duplicates'
    $r = New-Root 'retain'
    foreach ($v in '0.1.0', '0.2.0', '0.3.0', '0.4.0', '0.4.0', '0.5.0') {
        New-FakeApp $r $v 'healthy'
        Save-KnownGood $r (Join-Path $r 'app') $v $true $false | Out-Null
        Start-Sleep -Milliseconds 20
    }
    $kept = @(Get-KnownGood $r | ForEach-Object { $_.version })
    Expect (($kept -join ',') -eq '0.5.0,0.4.0,0.3.0') "kept $($kept -join ',')"
    Expect (@(Get-ChildItem (Join-Path $r 'data\updates\known-good') -Directory).Count -eq 3) 'pruned folders removed from disk'
    Remove-Item (Join-Path $r 'data\updates\known-good') -Recurse -Force
    Write-Json (Join-Path $r 'data\updates\blocked-versions.json') @{ versions = @() }

    Write-Host 'Scenario 7: Rollback-MyDot.ps1 lists and restores'
    $r = New-Root 'manual'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'healthy'
    $listing = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $r 'Rollback-MyDot.ps1') -Root $r -List) -join "`n"
    Expect ($listing -match 'Installed version: 0\.16\.1' -and $listing -match 'v0\.16\.0' -and $listing -match 'verified healthy') 'script lists installed and known-good versions'
    $restoreOut = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $r 'Rollback-MyDot.ps1') -Root $r -Version 0.16.0 -NoLaunch) -join "`n"
    Expect ($LASTEXITCODE -eq 0 -and (Get-Content (Join-Path $r 'app\version.txt') -Raw).Trim() -eq '0.16.0') "script restores chosen version ($restoreOut)"
    Expect (Test-VersionBlocked $r '0.16.1') 'manually replaced version is blocked'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $r 'Rollback-MyDot.ps1') -Root $r -Unblock 0.16.1 | Out-Null
    Expect (-not (Test-VersionBlocked $r '0.16.1')) '-Unblock re-allows the version'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $r 'Rollback-MyDot.ps1') -Root $r -Version 9.9.9 -NoLaunch | Out-Null
    Expect ($LASTEXITCODE -ne 0) 'unknown version restores nothing'
    Expect (Test-Sentinels $r) 'data untouched by manual rollback'

    Write-Host 'Scenario 8: damaged known-good copy is refused'
    $r = New-Root 'damaged'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'healthy'
    $entry = (Get-KnownGood $r)[0]
    Set-Content (Join-Path $entry.folder 'sub\lib.dll') 'tampered'
    $threw = $false
    try { Restore-KnownGood $r $entry } catch { $threw = $true }
    Expect ($threw -and (Get-Content (Join-Path $r 'app\version.txt') -Raw).Trim() -eq '0.16.1') 'tampered copy not restored; current app left in place'

    Write-Host 'Scenario 9: updater inherits the application directory'
    $r = New-Root 'working-directory'
    New-FakeApp $r '0.16.0' 'healthy'
    $stage = Join-Path $r ('data\updates\stage-' + [Guid]::NewGuid())
    Copy-Item -LiteralPath (Join-Path $r 'app') -Destination $stage -Recurse
    Set-Content -LiteralPath (Join-Path $stage 'version.txt') '0.16.1'
    Write-Json (Join-Path $r 'data\updates\pending.json') ([pscustomobject]@{
        root = $r; stage = $stage; version = '0.16.1'; files = @(Get-DirectoryFiles $stage)
    })
    Copy-Item -LiteralPath (Join-Path $Repo 'runtime\apply-update.ps1') -Destination (Join-Path $r 'runtime')
    Add-Content -LiteralPath (Join-Path $r 'runtime\rollback-lib.ps1') -Value @'

function Watch-Update {
    param($Root, $Version, $Launch)
    Write-Json (Join-Path $Root 'data\updates\status.json') @{ state = 'installed'; version = $Version }
    return @{ result = 'stable' }
}
'@
    $installer = Start-Process powershell.exe -WindowStyle Hidden -PassThru -Wait `
        -WorkingDirectory (Join-Path $r 'app') `
        -ArgumentList @('-NoProfile', '-File', ('"' + (Join-Path $r 'runtime\apply-update.ps1') + '"'),
            '-Root', ('"' + $r + '"'), '-TargetPid', '2147483647')
    Expect ($installer.ExitCode -eq 0) 'real updater succeeds when launched from the folder it replaces'
    Expect ((Get-Content (Join-Path $r 'app\version.txt') -Raw).Trim() -eq '0.16.1') 'staged application replaces the old folder without a sharing violation'
    Expect (-not (Test-Path (Join-Path $r 'data\updates\pending.json'))) 'successful update consumes the pending manifest'
    Expect (@(Get-KnownGood $r).Count -eq 1 -and (Get-KnownGood $r)[0].version -eq '0.16.0') 'working-directory fix preserves the previous version'
    Expect (Test-Sentinels $r) 'working-directory fix leaves conversation, listening log and keys untouched'

    Write-Host 'Scenario 10: supervisor model unavailable on first start rolls back at once'
    $r = New-Root 'model-unavailable'
    New-FakeApp $r '0.16.0' 'healthy'
    Install-Fake $r '0.16.0' '0.16.1' 'model-unavailable'
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $out = Watch $r '0.16.1' @{ HealthSeconds = 60 }
    Expect ($out.result -eq 'rolled-back' -and $out.version -eq '0.16.0') 'unavailable model rolls back to the known-good version'
    Expect ($clock.Elapsed.TotalSeconds -lt 30) 'rollback does not wait for the health timeout'
    Expect ($out.text -match 'supervisor model was unavailable' -and $out.text -match 'model-unavailable') 'rollback reason names the model failure'
    Expect (Test-VersionBlocked $r '0.16.1') 'build with the unavailable model is blocked'
    Expect ((Read-Json (Join-Path $r 'data\updates\status.json')).error -match 'supervisor model') 'status.json records why'
    Expect ((Launched $r)[-1] -eq '0.16.0 healthy') 'known-good version relaunched'
    Expect (Test-Sentinels $r) 'data untouched after model rollback'
}
finally {
    foreach ($id in $global:procs) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 300
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failures.Count) { Write-Host "FAILED: $($failures.Count)"; exit 1 }
Write-Host 'ROLLBACK SELF-TESTS PASSED'


