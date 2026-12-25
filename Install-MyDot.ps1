<#
Installs myDot (Cortana edition) and everything it needs on a Windows 10/11 x64 laptop. Safe to run again: finished steps are skipped.

  .\Install-MyDot.ps1                       # installs to %LOCALAPPDATA%\myDot
  .\Install-MyDot.ps1 -InstallRoot D:\myDot -GitHubLogin my-github-name
  .\Install-MyDot.ps1 -DryRun               # prints the plan only; changes nothing

It needs internet. It does NOT sign in to anything for you: run `gh auth login` yourself afterwards (see the final message).

STANDING RULE (CONTRIBUTING.md): any change that adds a dependency, model, setting file or setup step must also update this script.
#>
[CmdletBinding()]
param(
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'myDot'),
    [string]$RepoUrl = 'https://github.com/johnjhusband/my.com.git',
    [string]$GitHubLogin = '',          # writes data\copilot-auth.json {"pinnedLogin": ...}; no token is ever written
    [switch]$SkipModels,                # skip voices and the Whisper download
    [switch]$WithKeywordSpotter,        # also fetch the optional keyword spotter + Silero VAD (feature is off by default)
    [switch]$NoStartup,                 # do not register myDot to start when you sign in
    [switch]$DryRun
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$warnings = New-Object System.Collections.Generic.List[string]
function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Note($text) { Write-Host "   $text" }
function Warn($text) { $warnings.Add($text); Write-Host "   WARNING: $text" -ForegroundColor Yellow }
function Plan($text) { Write-Host "   DRY RUN: $text" }
function Refresh-Path {
    $machine = [Environment]::GetEnvironmentVariable('Path', 'Machine'); $user = [Environment]::GetEnvironmentVariable('Path', 'User')
    $env:Path = "$machine;$user"
}
function Have($command) { [bool](Get-Command $command -ErrorAction SilentlyContinue) }

# ---- pinned downloads (all hash-checked; sources as recorded in data\voices\SOURCES.md of the dev machine) ----
$Piper = @{ Url = 'https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip'; Sha = 'f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea' }
$Sherpa = @{ Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MD-Release.tar.bz2'; Sha = '5a1ad01f99cc4ccb4dfd2078d55bd96a3b22b369e9c55d293202f5851919a84a' }
$Kokoro = @{ Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_0.tar.bz2'; Sha = '60703707bc05ccd48d60e1eb723f38b07d6e474795a0b6a588d7220400e0f7a4' }
$PiperVoices = @(
    @{ Name = 'en_US-ryan-high';     Path = 'en/en_US/ryan/high';      Sha = 'b3990d7606e183ec8dbfba70a4607074f162de1a0c412e0180d1ff60bb154eca' },
    @{ Name = 'en_US-john-medium';   Path = 'en/en_US/john/medium';    Sha = '789c6c875726e627ddee93d51d8727859abe9c091c3d141591f4b83c2072e988' },
    @{ Name = 'en_US-norman-medium'; Path = 'en/en_US/norman/medium';  Sha = 'b9739443232a80a59c7d18810dd856899bf16a7964725f5ab81ea49b1351cb71' },
    @{ Name = 'en_US-lessac-high';   Path = 'en/en_US/lessac/high';    Sha = '4cabf7c3a638017137f34a1516522032d4fe3f38228a843cc9b764ddcbcd9e09' },
    @{ Name = 'en_GB-cori-high';     Path = 'en/en_GB/cori/high';      Sha = '470b4dd634c98f8a4850d7626ffc3dfc90774628eeef6605a6dd8f88f30a5903' },
    @{ Name = 'en_US-kristin-medium';Path = 'en/en_US/kristin/medium'; Sha = '5849957f929cbf720c258f8458692d6103fff2f0e3d3b19c8259474bb06a18d4' })
$Kws = @{ Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/kws-models/sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01.tar.bz2'; Sha = 'f170013b4716e41b62b9bfd809687c207cef798ef9bc6534d524e17af9b6561a'; Folder = 'sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01' }
$GlinerBase = 'https://huggingface.co/knowledgator/gliner-pii-base-v1.0/resolve/5401231a6168725c3e8c7255a8992d6160db4f3d'
$Gliner = @(
    @{ Url = "$GlinerBase/onnx/model_quint8.onnx"; Sha = '0514C8FD86D0513CE5351A3267F132B57D5BCD8F99A90D43CDE1228092881D19'; Name = 'model_quint8.onnx' },
    @{ Url = "$GlinerBase/tokenizer.json"; Sha = 'EE028763434D18611C1C36356EA1D050E90A9FA94EDE57FAC48B39F85F818AD1'; Name = 'tokenizer.json' })
$Vad = @{ Url = 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx'; Sha = '9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6' }

function Get-Verified([string]$Url, [string]$Sha, [string]$Destination) {
    if ((Test-Path $Destination) -and ((Get-FileHash $Destination -Algorithm SHA256).Hash -ieq $Sha)) { Note "have $(Split-Path $Destination -Leaf)"; return }
    New-Item -ItemType Directory -Path (Split-Path $Destination) -Force | Out-Null
    $part = "$Destination.part"
    Note "downloading $(Split-Path $Destination -Leaf)"
    Invoke-WebRequest -Uri $Url -OutFile $part -UseBasicParsing
    $actual = (Get-FileHash $part -Algorithm SHA256).Hash
    if ($actual -ine $Sha) { Remove-Item $part -Force; throw "Hash mismatch for $Url (expected $Sha, got $actual). Nothing was installed from it." }
    Move-Item $part $Destination -Force
}
function Expand-Tar([string]$Archive, [string]$Into) {
    New-Item -ItemType Directory -Path $Into -Force | Out-Null
    tar -xf $Archive -C $Into
    if ($LASTEXITCODE) { throw "Could not extract $Archive" }
}
function Winget-Install([string]$Id, [string]$Label) {
    if (-not (Have winget)) { throw "winget is not available, so $Label cannot be installed automatically. Install 'App Installer' from the Microsoft Store and run this script again." }
    Note "installing $Label with winget"
    winget install --id $Id -e --silent --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -and $LASTEXITCODE -ne -1978335189) { throw "winget could not install $Label (exit $LASTEXITCODE)." } # -1978335189 = already installed
    Refresh-Path
}

if ($DryRun) {
    Write-Host 'DRY RUN: nothing will be changed. Steps this script performs:' -ForegroundColor Cyan
    @("1  check Windows x64 and winget",
      "2  install .NET 10 Desktop Runtime, Node.js LTS, Git, GitHub CLI (winget; skipped when present); check Microsoft Edge",
      "3  git clone $RepoUrl -> $InstallRoot (or leave an existing checkout alone)",
      "4  install the .NET 10 SDK privately into $InstallRoot\.tools\dotnet (the updater builds with it)",
      "5  npm install (pinned @github/copilot-sdk and its Windows runtime) in $InstallRoot",
      "6  dotnet publish -> $InstallRoot\app (restores NAudio, Whisper.net, Foundry Local, sherpa-onnx from NuGet)",
      $(if ($SkipModels) { "7  models SKIPPED (-SkipModels)" } else { "7  hash-checked downloads into $InstallRoot\data: Piper + 6 voices, sherpa-onnx tools, Kokoro-82M, the GLiNER private-information model (about 205 MB); then myDot.exe --speech-check downloads Whisper (Foundry) with no microphone" }),
      $(if ($WithKeywordSpotter) { "8  optional keyword spotter + Silero VAD into data\speech\kws" } else { "7b keyword spotter and Silero VAD not requested (feature is off by default)" }),
      "8  install the Windows OCR language pack for your profile language (asks for administrator permission once)",
      "9  write data\copilot-auth.json only when -GitHubLogin is given; report whether gh is signed in",
      ("10 Start Menu shortcut 'myDot'" + $(if ($NoStartup) { "; startup entry SKIPPED (-NoStartup)" } else { " and the sign-in startup entry" }))) | ForEach-Object { Write-Host "   $_" }
    return
}

# ---- 1. preflight ----
Step '1. Checking this computer'
if (-not [Environment]::Is64BitOperatingSystem) { throw 'myDot needs 64-bit Windows.' }
if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { Warn 'ARM64 Windows: myDot is built for x64 and runs under emulation; speech models may be slow.' }
if ([Environment]::OSVersion.Version.Build -lt 19041) { throw 'myDot needs Windows 10 version 2004 (build 19041) or newer.' }
Note 'Windows is new enough.'

# ---- 2. programs ----
Step '2. Programs'
if (-not (Have winget)) { Warn 'winget is missing; programs that are not already installed cannot be added automatically.' }
$desktopRuntime = (Have dotnet) -and ((dotnet --list-runtimes 2>$null) -match 'Microsoft\.WindowsDesktop\.App 10\.')
if ($desktopRuntime) { Note '.NET 10 Desktop Runtime present' } else { Winget-Install 'Microsoft.DotNet.DesktopRuntime.10' '.NET 10 Desktop Runtime' }
if (Have node) { Note "Node.js present ($(node --version))" } else { Winget-Install 'OpenJS.NodeJS.LTS' 'Node.js LTS' }
if (Have git) { Note 'Git present' } else { Winget-Install 'Git.Git' 'Git' }
if (Have gh) { Note 'GitHub CLI present' } else { Winget-Install 'GitHub.cli' 'GitHub CLI' }
foreach ($needed in 'node', 'npm', 'git', 'gh') { if (-not (Have $needed)) { throw "$needed is still not on PATH after installing. Close this window, open a new PowerShell and run the script again." } }
$edge = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe' -ErrorAction SilentlyContinue) -or (Test-Path "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe")
if ($edge) { Note 'Microsoft Edge present' } else { Winget-Install 'Microsoft.Edge' 'Microsoft Edge' }

# ---- 3. source ----
Step "3. myDot source in $InstallRoot"
if (Test-Path (Join-Path $InstallRoot 'runtime\host.mjs')) { Note 'existing myDot checkout found; leaving it as is (updates come from inside the app).' }
else {
    if ((Test-Path $InstallRoot) -and (Get-ChildItem $InstallRoot -Force | Select-Object -First 1)) { throw "$InstallRoot exists, is not empty and is not a myDot folder. Choose another -InstallRoot." }
    New-Item -ItemType Directory -Path (Split-Path $InstallRoot -Parent) -Force | Out-Null
    git clone $RepoUrl $InstallRoot
    if ($LASTEXITCODE) { throw 'git clone failed.' }
}
Set-Location $InstallRoot

# ---- 4. private .NET SDK (runtime\release.mjs builds updates with .tools\dotnet\dotnet.exe) ----
Step '4. .NET SDK for building and updating'
$sdkExe = Join-Path $InstallRoot '.tools\dotnet\dotnet.exe'
if (Test-Path $sdkExe) { Note 'SDK present' }
else {
    $script = Join-Path $env:TEMP 'dotnet-install.ps1'
    Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script -UseBasicParsing
    # The script is Authenticode-signed by Microsoft; refuse to run it unless the signature is valid.
    $signature = Get-AuthenticodeSignature -FilePath $script
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
        Remove-Item $script -Force -ErrorAction SilentlyContinue
        throw "dotnet-install.ps1 does not have a valid Microsoft signature (status: $($signature.Status))."
    }
    & $script -Channel 10.0 -InstallDir (Join-Path $InstallRoot '.tools\dotnet') -NoPath
    if (-not (Test-Path $sdkExe)) { throw '.NET SDK install failed.' }
    Remove-Item $script -Force -ErrorAction SilentlyContinue
}

# ---- 5. npm ----
Step '5. Node packages'
npm install --no-audit --no-fund
if ($LASTEXITCODE) { throw 'npm install failed.' }

# ---- 6. build ----
Step '6. Building the app'
& $sdkExe publish MyDot.csproj -c Release --self-contained false -o (Join-Path $InstallRoot 'app') --nologo --verbosity minimal
if ($LASTEXITCODE) { throw 'dotnet publish failed.' }
$exe = Join-Path $InstallRoot 'app\myDot.exe'
if (-not (Test-Path $exe)) { throw 'The build did not produce app\myDot.exe.' }
New-Item -ItemType Directory -Path (Join-Path $InstallRoot 'data') -Force | Out-Null

# ---- 7. models ----
if ($SkipModels) { Step '7. Models skipped (-SkipModels). Voices will be Windows-only, Whisper downloads on first use, and the private-information model downloads the first time the filter runs.' }
else {
    Step '7. Voices and speech models'
    $voices = Join-Path $InstallRoot 'data\voices'
    $cache = Join-Path $env:TEMP 'mydot-installer-cache'
    # Piper engine
    if (-not (Test-Path (Join-Path $voices 'engine\piper\piper.exe'))) {
        $zip = Join-Path $cache 'piper_windows_amd64.zip'; Get-Verified $Piper.Url $Piper.Sha $zip
        $tmp = Join-Path $cache 'piper-x'; if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
        Expand-Archive $zip $tmp -Force
        New-Item -ItemType Directory -Path (Join-Path $voices 'engine') -Force | Out-Null
        Move-Item (Join-Path $tmp 'piper') (Join-Path $voices 'engine\piper') -Force
    } else { Note 'Piper engine present' }
    # Piper voices
    foreach ($v in $PiperVoices) {
        $base = "https://huggingface.co/rhasspy/piper-voices/resolve/main/$($v.Path)/$($v.Name)"
        Get-Verified "$base.onnx" $v.Sha (Join-Path $voices "$($v.Name).onnx")
        $json = Join-Path $voices "$($v.Name).onnx.json"
        if (-not (Test-Path $json)) { Invoke-WebRequest -Uri "$base.onnx.json" -OutFile $json -UseBasicParsing }
    }
    # sherpa-onnx tools (used by Kokoro)
    if (-not (Test-Path (Join-Path $voices 'engine\sherpa\sherpa-onnx-offline-tts.exe'))) {
        $archive = Join-Path $cache 'sherpa-onnx-win-x64.tar.bz2'; Get-Verified $Sherpa.Url $Sherpa.Sha $archive
        $tmp = Join-Path $cache 'sherpa-x'; if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
        Expand-Tar $archive $tmp
        $bin = Get-ChildItem $tmp -Directory | ForEach-Object { Join-Path $_.FullName 'bin' } | Where-Object { Test-Path $_ } | Select-Object -First 1
        if (-not $bin) { throw 'The sherpa-onnx archive had no bin folder.' }
        New-Item -ItemType Directory -Path (Join-Path $voices 'engine\sherpa') -Force | Out-Null
        Copy-Item (Join-Path $bin '*') (Join-Path $voices 'engine\sherpa') -Force
    } else { Note 'sherpa-onnx tools present' }
    # Kokoro-82M
    if (-not (Test-Path (Join-Path $voices 'kokoro\model.onnx'))) {
        $archive = Join-Path $cache 'kokoro-multi-lang-v1_0.tar.bz2'; Get-Verified $Kokoro.Url $Kokoro.Sha $archive
        $tmp = Join-Path $cache 'kokoro-x'; if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
        Expand-Tar $archive $tmp
        $folder = Get-ChildItem $tmp -Directory | Select-Object -First 1
        New-Item -ItemType Directory -Path (Join-Path $voices 'kokoro') -Force | Out-Null
        Copy-Item (Join-Path $folder.FullName '*') (Join-Path $voices 'kokoro') -Recurse -Force
    } else { Note 'Kokoro present' }
    # Optional keyword spotter + VAD
    if ($WithKeywordSpotter) {
        $kwsDir = Join-Path $InstallRoot 'data\speech\kws'
        if (-not (Test-Path (Join-Path $kwsDir $Kws.Folder))) {
            $archive = Join-Path $cache 'kws.tar.bz2'; Get-Verified $Kws.Url $Kws.Sha $archive
            Expand-Tar $archive $kwsDir
        } else { Note 'keyword spotter present' }
        Get-Verified $Vad.Url $Vad.Sha (Join-Path $kwsDir 'silero_vad.onnx')
    }
    # Private-information filter model (GLiNER, Apache-2.0, about 205 MB), loaded by myDot from data\models\gliner
    foreach ($g in $Gliner) { Get-Verified $g.Url $g.Sha (Join-Path $InstallRoot "data\models\gliner\$($g.Name)") }
    Remove-Item $cache -Recurse -Force -ErrorAction SilentlyContinue
    # Whisper through Foundry Local: myDot downloads it the first time speech loads; do that now. No microphone, no audio output.
    Note 'fetching the Whisper model (this can take several minutes)'
    $check = Start-Process $exe -ArgumentList '--root', "`"$InstallRoot`"", '--speech-check' -Wait -PassThru -WindowStyle Hidden
    if ($check.ExitCode -ne 0) { Warn "The Whisper download check exited with code $($check.ExitCode). myDot will retry the download the first time it starts." }
}

# ---- 8. OCR language pack (needs administrator permission) ----
Step '8. Windows OCR language pack (screen privacy check)'
$tag = try { (Get-WinUserLanguageList)[0].LanguageTag } catch { 'en-US' }
if (-not $tag) { $tag = 'en-US' }
$ocrScript = "`$n = 'Language.OCR~~~$tag~0.0.1.0'; `$c = Get-WindowsCapability -Online -Name `$n; if (`$c.State -ne 'Installed') { Add-WindowsCapability -Online -Name `$n | Out-Null }; if ((Get-WindowsCapability -Online -Name `$n).State -eq 'Installed') { exit 0 } else { exit 1 }"
try {
    $ocr = Start-Process powershell -Verb RunAs -ArgumentList '-NoProfile', '-Command', $ocrScript -Wait -PassThru
    if ($ocr.ExitCode -eq 0) { Note "OCR language pack for $tag is installed" } else { Warn "The OCR language pack for $tag did not install. Add it in Settings > Time & language > Language & region. Until then screenshots still work but the text check is skipped and says so." }
} catch { Warn 'Administrator permission was declined, so the OCR language pack was not installed. Add it in Settings > Time & language > Language & region; until then screenshot text checks are skipped (and the result says so).' }

# ---- 9. Copilot setup ----
Step '9. Copilot setup'
if ($GitHubLogin) {
    ConvertTo-Json @{ pinnedLogin = $GitHubLogin } | Set-Content (Join-Path $InstallRoot 'data\copilot-auth.json') -Encoding UTF8
    Note "pinned the Copilot sign-in to GitHub account $GitHubLogin"
} else { Note 'no -GitHubLogin given; myDot uses its default pinned account name unless you set one later in data\copilot-auth.json.' }
gh auth status 2>$null | Out-Null
$signedIn = ($LASTEXITCODE -eq 0)
if ($signedIn) { Note 'gh is signed in' } else { Warn 'gh is not signed in. Only you can do this: run `gh auth login` (as the pinned account) once.' }

# ---- 10. shortcut and startup ----
Step '10. Start Menu shortcut and startup'
$edition = Get-Content (Join-Path $InstallRoot 'engine\copilot\edition.json') -Raw | ConvertFrom-Json
$name = ($edition.startMenuName -replace '[\\/:*?"<>|]', '')
$link = Join-Path ([Environment]::GetFolderPath('Programs')) "$name.lnk"
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($link)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = Join-Path $InstallRoot 'app'
$shortcut.Description = $name
$shortcut.Save()
Note "shortcut: $link"
if ($NoStartup) { Note 'startup entry skipped' }
else {
    $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty -Path $run -Name $edition.startupRegistryValue -Value ('"{0}" --root "{1}" --startup' -f $exe, $InstallRoot)
    New-Item -ItemType Directory -Path (Join-Path $InstallRoot 'data') -Force | Out-Null
    Set-Content (Join-Path $InstallRoot 'data\startup-settings.json') '{"enabled":true}' -Encoding ASCII
    Note 'myDot will start when you sign in to Windows'
}

Write-Host "`nmyDot is installed in $InstallRoot" -ForegroundColor Green
Write-Host 'Still yours to do (nothing here can be done for you):'
if (-not $signedIn) { Write-Host '  - run:  gh auth login   (sign in as the GitHub account that has Copilot)' }
Write-Host '  - Microsoft work connectors and skills are personal: add ~\.copilot\mcp-config.json and ~\.copilot\skills if you use them.'
Write-Host '  - Start myDot from the Start Menu. The first start shows a recording notice you must acknowledge before listening begins.'
if ($warnings.Count) { Write-Host "`nWarnings:" -ForegroundColor Yellow; $warnings | ForEach-Object { Write-Host "  - $_" } }
