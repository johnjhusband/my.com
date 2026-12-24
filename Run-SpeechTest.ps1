# Parakeet vs Whisper test. Run from the myDot folder:  .\Run-SpeechTest.ps1
# Records the sentences (a console window opens), then compares both engines and prints WER, latency and a recommendation.
# -CompareOnly skips recording. -Exe points at myDot.exe if it is not in the default location. Audio stays under data\speech-test.
param([switch]$CompareOnly, [string]$Exe, [bool]$DownloadParakeet = $true)
$root = $PSScriptRoot
if (-not $Exe) { $Exe = @("$root\app\myDot.exe", "$root\myDot.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1 }
if (-not $Exe -or -not (Test-Path $Exe)) { Write-Error "myDot.exe not found; pass -Exe <path>."; exit 2 }
if (-not $CompareOnly) { Start-Process -FilePath $Exe -ArgumentList @('--speech-record', "`"$root\tests\speech-test-sentences.txt`"", '--root', "`"$root`"") -Wait }
$compareArgs = @('--speech-compare', "$root\data\speech-test", '--root', $root)
if ($DownloadParakeet) { $compareArgs += '--download-parakeet' }
& $Exe @compareArgs | Out-Host
