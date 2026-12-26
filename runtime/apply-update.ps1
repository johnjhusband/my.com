param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][int]$TargetPid)
$ErrorActionPreference = 'Stop'
$Root = [IO.Path]::GetFullPath($Root)
. (Join-Path $PSScriptRoot 'rollback-lib.ps1')
$directory = Join-Path $Root 'data\updates'
$manifest = Join-Path $directory 'pending.json'
$status = Join-Path $directory 'status.json'
try {
    # DO NOT REMOVE OR CHANGE THESE TWO LINES (guarded by tests\updater-guard.test.mjs and rollback-selftest Scenario 9).
    # The updater inherits the app's working directory (app\); if it is not moved to the project root
    # before the app folder is replaced, the updater itself locks the folder it is replacing.
    Set-Location -LiteralPath $Root
    [Environment]::CurrentDirectory = $Root
    $release = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    $stage = [IO.Path]::GetFullPath($release.stage)
    $app = Join-Path $Root 'app'
    if ($release.root -ne $Root -or [IO.Path]::GetDirectoryName($stage) -ne $directory -or
        [IO.Path]::GetFileName($stage) -notmatch '^stage-[a-f0-9-]+$') { throw 'Invalid release target.' }
    if (Test-VersionBlocked $Root $release.version) { throw "Version $($release.version) was rolled back earlier and is blocked. Use a new version number, or run Rollback-MyDot.ps1 -Unblock $($release.version)." }
    $process = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if ($process) {
        if ($process.Path -ne (Join-Path $app 'myDot.exe')) { throw 'Update target process is not the installed myDot application.' }
        if (-not $process.WaitForExit(120000)) { throw 'myDot did not close; installed files were not replaced.' }
    }
    foreach ($file in $release.files) {
        $path = [IO.Path]::GetFullPath((Join-Path $stage $file.path))
        if (-not $path.StartsWith($stage + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Release path escapes staging.' }
        if ((Get-FileSha256 $path) -ne $file.sha256) { throw 'Release verification failed.' }
    }
    $inventory = Join-Path $directory 'installed-files.json'
    $managed = @{}
    $known = $release.files
    if (Test-Path -LiteralPath $inventory) { $known = (Get-Content -LiteralPath $inventory -Raw | ConvertFrom-Json).files }
    foreach ($file in $known) { $managed[$file.path.ToLowerInvariant()] = $true }
    foreach ($path in [IO.Directory]::EnumerateFiles($app, '*', [IO.SearchOption]::AllDirectories)) {
        $relative = $path.Substring($app.Length + 1).ToLowerInvariant()
        if (-not $managed.ContainsKey($relative)) { throw "Unmanaged application file will not be removed: $relative" }
    }

    # The app being replaced becomes the known-good copy; it is "verified" when it reported healthy while running.
    $previousVersion = Get-InstalledVersion $Root
    if (-not $previousVersion) { throw 'The installed version could not be determined, so no known-good copy could be kept.' }
    $marker = Read-Json (Join-Path $directory 'healthy.json')
    $live = Read-Json (Join-Path $Root 'data\app-status.json')
    $verified = [bool](($marker -and $marker.version -eq $previousVersion) -or
        ($live -and $live.version -eq $previousVersion -and $live.runtimeReady))
    $retired = Join-Path $directory ('retired-' + [Guid]::NewGuid().ToString())
    [IO.Directory]::Move($app, $retired)
    try { [IO.Directory]::Move($stage, $app) }
    catch { [IO.Directory]::Move($retired, $app); throw }
    try { Save-KnownGood $Root $retired $previousVersion $verified $true | Out-Null }
    catch {
        [IO.Directory]::Move($app, $stage)
        [IO.Directory]::Move($retired, $app)
        throw
    }
    Remove-Item -LiteralPath $manifest
    Remove-Item -LiteralPath (Join-Path $directory 'healthy.json') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $directory 'health-failure.json') -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath (Join-Path $directory 'rollback-notice.json') -Force -ErrorAction SilentlyContinue
    Write-Json $inventory ([pscustomobject]@{ version = $release.version; files = @($release.files) })

    # This script runs outside the new build, so it can still roll back if that build never comes up.
    $result = Watch-Update -Root $Root -Version $release.version -Launch { Start-MyDotApp $Root }
    if ($result.result -eq 'rolled-back') { exit 2 }
    if ($result.result -eq 'failed') { exit 1 }
    exit 0
}
catch {
    @{state='failed';error=$_.Exception.Message;checkedAt=[DateTimeOffset]::UtcNow.ToString('o')} |
        ConvertTo-Json | Set-Content -LiteralPath $status -Encoding UTF8
    exit 1
}
