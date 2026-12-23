param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][int]$TargetPid)
$ErrorActionPreference = 'Stop'
$Root = [IO.Path]::GetFullPath($Root)
$directory = Join-Path $Root 'data\updates'
$manifest = Join-Path $directory 'pending.json'
$retired = $null
try {
    $release = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
    $stage = [IO.Path]::GetFullPath($release.stage)
    $app = Join-Path $Root 'app'
    if ($release.root -ne $Root -or [IO.Path]::GetDirectoryName($stage) -ne $directory -or
        [IO.Path]::GetFileName($stage) -notmatch '^stage-[a-f0-9-]+$') { throw 'Invalid release target.' }
    $process = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if ($process) {
        if ($process.Path -ne (Join-Path $app 'myDot.exe')) { throw 'Update target process is not the installed myDot application.' }
        if (-not $process.WaitForExit(120000)) { throw 'myDot did not close; installed files were not replaced.' }
    }
    foreach ($file in $release.files) {
        $path = [IO.Path]::GetFullPath((Join-Path $stage $file.path))
        if (-not $path.StartsWith($stage + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Release path escapes staging.' }
        $sha = [Security.Cryptography.SHA256]::Create()
        $input = [IO.File]::OpenRead($path)
        try { $hash = [BitConverter]::ToString($sha.ComputeHash($input)).Replace('-', '') }
        finally { $input.Dispose(); $sha.Dispose() }
        if ($hash -ne $file.sha256) { throw 'Release verification failed.' }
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
    $retired = Join-Path $directory ('retired-' + [Guid]::NewGuid().ToString())
    [IO.Directory]::Move($app, $retired)
    try { [IO.Directory]::Move($stage, $app) }
    catch { [IO.Directory]::Move($retired, $app); throw }
    Remove-Item -LiteralPath $manifest
    $started = Start-Process -FilePath (Join-Path $app 'myDot.exe') -ArgumentList @('--root', ('"' + $Root + '"')) -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(120)
    do {
        Start-Sleep -Milliseconds 500
        $health = $null
        try { $health = Get-Content -LiteralPath (Join-Path $Root 'data\app-status.json') -Raw | ConvertFrom-Json } catch {}
        if ($health -and $health.pid -eq $started.Id -and $health.runtimeReady -and
            $health.version -eq $release.version -and -not $health.microphoneOpen) {
            [IO.Directory]::Delete($retired, $true)
            $retired = $null
            @{version=$release.version;files=$release.files} | ConvertTo-Json -Depth 6 |
                Set-Content -LiteralPath $inventory -Encoding UTF8
            @{state='installed';version=$release.version;pid=$started.Id;checkedAt=[DateTimeOffset]::UtcNow.ToString('o')} |
                ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'status.json') -Encoding UTF8
            exit 0
        }
        $started.Refresh()
        if ($started.HasExited) { throw 'Updated myDot exited before readiness was verified.' }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Updated myDot did not report readiness within two minutes.'
}
catch {
    @{state='failed';error=$_.Exception.Message;retired=$retired;checkedAt=[DateTimeOffset]::UtcNow.ToString('o')} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $directory 'status.json') -Encoding UTF8
    exit 1
}
