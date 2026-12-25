<#
Creates the Start Menu shortcut for an edition folder. Written to be run once by the user; it is never run by the build or by tests.
The name and the --edition argument come from the edition manifest, so Cortana's shortcut is untouched.

  .\scripts\New-EditionShortcut.ps1 -Root D:\myDot-Claude            # creates "myDot (Claude).lnk"
  .\scripts\New-EditionShortcut.ps1 -Root D:\myDot-Claude -DryRun    # prints what it would create
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Root,
    [ValidatePattern('^[a-z][a-z0-9-]{0,30}$')][string]$Edition = 'claude',
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path $Root).Path
$exe = Join-Path $Root 'app\myDot.exe'
if (-not (Test-Path $exe) -and -not $DryRun) { throw "No $exe; run Setup-Edition.ps1 first." }
$manifest = Get-ChildItem (Join-Path $Root 'engine') -Filter edition.json -Recurse | ForEach-Object { Get-Content $_.FullName -Raw | ConvertFrom-Json } | Where-Object { $_.edition -eq $Edition } | Select-Object -First 1
if (-not $manifest -or -not $manifest.startMenuName) { throw "Edition '$Edition' declares no startMenuName." }
$name = $manifest.startMenuName -replace '[\\/:*?"<>|]', ''
$link = Join-Path ([Environment]::GetFolderPath('Programs')) "$name.lnk"
if ($DryRun) { "DRY RUN: would create $link -> $exe --edition $Edition (working folder $Root\app)"; return }
if (Test-Path $link) { throw "$link already exists; remove it first if you want it replaced." }
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($link)
$shortcut.TargetPath = $exe
$shortcut.Arguments = "--edition $Edition"
$shortcut.WorkingDirectory = Join-Path $Root 'app'
$shortcut.Description = $name
$shortcut.Save()
"Created $link"
