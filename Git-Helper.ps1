<#
.SYNOPSIS  Check-in / check-out helper for myDot source (git). Never touches data\.
.EXAMPLE   .\Git-Helper.ps1 checkpoint "0.15.1: rollback support"   # check in after EACH finished chunk of work, not daily
.EXAMPLE   .\Git-Helper.ps1 list
.EXAMPLE   .\Git-Helper.ps1 restore v0.14.1              # export source to a separate folder (default)
.EXAMPLE   .\Git-Helper.ps1 restore v0.14.1 -InPlace     # safety checkpoint first, then switch working tree
.EXAMPLE   .\Git-Helper.ps1 tag v0.15.1 "installed"      # tag HEAD after install
#>
param(
  [Parameter(Position = 0)][ValidateSet('checkpoint', 'list', 'restore', 'tag', 'help')][string]$Command = 'help',
  [Parameter(Position = 1)][string]$Arg1,
  [Parameter(Position = 2)][string]$Arg2,
  [switch]$InPlace,
  [switch]$Push
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root

function Git { & git.exe @args; if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed" } }

function Save-Checkpoint([string]$msg) {
  # Stage tracked changes and new files; .gitignore keeps data\, app\, bin, obj, keys and settings out.
  Git add -A
  $pending = git status --porcelain --untracked-files=no
  if ($pending) {
    Git commit -m $msg -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
  } else { Write-Host 'Nothing to commit; checkpointing current HEAD.' }
  $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
  $tag = "checkpoint/$stamp"
  Git tag -a $tag -m $msg
  Write-Host "Checkpoint $tag at $(git rev-parse --short HEAD)"
  if ($Push) { Git push origin HEAD; Git push origin $tag }
  return $tag
}

switch ($Command) {
  'checkpoint' {
    if (-not $Arg1) { throw 'Usage: Git-Helper.ps1 checkpoint "message"' }
    [void](Save-Checkpoint $Arg1)
  }
  'tag' {
    if (-not $Arg1) { throw 'Usage: Git-Helper.ps1 tag vX.Y.Z ["message"]' }
    $m = if ($Arg2) { $Arg2 } else { "Release $Arg1" }
    Git tag -a $Arg1 -m $m
    if ($Push) { Git push origin $Arg1 }
    Write-Host "Tagged $Arg1 at $(git rev-parse --short HEAD)"
  }
  'list' {
    Write-Host '== Version tags =='
    git --no-pager tag -l 'v*' --sort=-version:refname --format='%(refname:short)  %(objectname:short)  %(subject)'
    Write-Host "`n== Recent checkpoints =="
    git --no-pager tag -l 'checkpoint/*' --sort=-creatordate --format='%(refname:short)  %(objectname:short)  %(subject)' | Select-Object -First 15
    Write-Host "`n== Recent commits =="
    git --no-pager log --oneline -15
    $dirty = git status --porcelain --untracked-files=no
    if ($dirty) { Write-Host "`nUncommitted changes present:"; $dirty }
  }
  'restore' {
    if (-not $Arg1) { throw 'Usage: Git-Helper.ps1 restore <tag-or-commit> [-InPlace]' }
    git rev-parse --verify --quiet "$Arg1^{commit}" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Unknown tag or commit: $Arg1" }
    if (-not $InPlace) {
      $safe = ($Arg1 -replace '[^\w\.\-]', '_')
      $dest = Join-Path (Split-Path $root -Parent) "myDot-restore-$safe"
      if (Test-Path $dest) { throw "Destination exists: $dest" }
      New-Item -ItemType Directory -Path $dest | Out-Null
      git archive --format=tar $Arg1 | tar -x -C $dest
      if ($LASTEXITCODE -ne 0) { throw 'export failed' }
      Write-Host "Source of $Arg1 exported to $dest (current tree untouched)."
    } else {
      $dirty = git status --porcelain --untracked-files=no
      if ($dirty) { [void](Save-Checkpoint "Safety checkpoint before restoring $Arg1") }
      else { Write-Host 'Working tree clean; no safety checkpoint needed.' }
      $branch = "restore/$($Arg1 -replace '[^\w\.\-]', '_')-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
      Git switch -c $branch $Arg1
      Write-Host "Working tree now at $Arg1 on branch $branch. Return with: git switch main"
    }
  }
  default { Get-Help $PSCommandPath | Out-String | Write-Host }
}
