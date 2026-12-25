<#
Creates a separate folder for an edition (default: claude) that runs beside the Cortana edition without sharing any file with it:
its own project copy, its own data\ (conversation, settings, listening log, updates, rollback), its own app\myDot.exe, mutex and
startup value (from engine\<engine>\edition.json). Nothing here touches another edition's folder.

  .\scripts\Setup-Edition.ps1 -Target D:\myDot-Claude            # copies the committed tree, builds, writes data\edition.txt
  .\scripts\Setup-Edition.ps1 -Target D:\myDot-Claude -DryRun    # prints the plan only

Updates are never forced: the edition folder is a normal myDot root, so it updates only when its own user accepts an update.
No tokens are read or written; sign in once with the Claude Code CLI on this account.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Target,
    [ValidatePattern('^[a-z][a-z0-9-]{0,30}$')][string]$Edition = 'claude',
    [string]$Source = (Split-Path -Parent $PSScriptRoot),
    [string]$Dotnet = 'dotnet',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$Source = (Resolve-Path $Source).Path
$Target = [IO.Path]::GetFullPath($Target)
if ($Target.TrimEnd('\') -ieq $Source.TrimEnd('\')) { throw 'The edition folder must differ from the source folder.' }
if ((Test-Path $Target) -and (Get-ChildItem $Target -Force | Select-Object -First 1)) { throw "Target '$Target' exists and is not empty; refusing to overwrite another install." }
$manifest = Get-ChildItem (Join-Path $Source 'engine') -Filter edition.json -Recurse | Where-Object { (Get-Content $_.FullName -Raw | ConvertFrom-Json).edition -eq $Edition } | Select-Object -First 1
if (-not $manifest) { throw "No engine\<engine>\edition.json declares edition '$Edition'." }
$engineDir = Split-Path -Parent $manifest.FullName
$rel = [IO.Path]::GetRelativePath($Source, $engineDir)

$plan = @(
    "git archive HEAD of $Source -> $Target (committed files only; no data\, no app\)",
    "npm install in $Target",
    "npm install in $Target\$rel when it has a package.json",
    "dotnet publish -c Release -> $Target\app",
    "write $Target\data\edition.txt = $Edition")
if ($DryRun) { $plan | ForEach-Object { "DRY RUN: $_" }; return }

New-Item -ItemType Directory -Path $Target -Force | Out-Null
$tar = Join-Path ([IO.Path]::GetTempPath()) ("mydot-edition-" + [guid]::NewGuid().ToString('N') + '.tar')
try {
    git -C $Source archive --format=tar -o $tar HEAD
    if ($LASTEXITCODE) { throw 'git archive failed.' }
    tar -xf $tar -C $Target
    if ($LASTEXITCODE) { throw 'tar extract failed.' }
} finally { Remove-Item $tar -Force -ErrorAction SilentlyContinue }

Push-Location $Target
try {
    npm install --no-audit --no-fund
    if ($LASTEXITCODE) { throw 'npm install failed.' }
    if (Test-Path (Join-Path $rel 'package.json')) {
        Push-Location $rel
        try { npm install --no-audit --no-fund; if ($LASTEXITCODE) { throw 'engine npm install failed.' } } finally { Pop-Location }
    }
    & $Dotnet publish MyDot.csproj -c Release -o (Join-Path $Target 'app')
    if ($LASTEXITCODE) { throw 'dotnet publish failed.' }
    New-Item -ItemType Directory -Path (Join-Path $Target 'data') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $Target 'data\edition.txt'), "$Edition`n")
} finally { Pop-Location }
"Edition '$Edition' is ready in $Target. Run $Target\app\myDot.exe; add a Start Menu shortcut with scripts\New-EditionShortcut.ps1."
