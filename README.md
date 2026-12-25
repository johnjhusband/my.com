# myDot

myDot is a Windows desktop voice and text supervisor. Its default persona is **Cortana**: she listens for a wake word, converses, and delegates work to background GitHub Copilot workers that she supervises and reports on.

**New here?** Read the plain-language [user guide](docs/USER-GUIDE.md). Developers: [architecture guide](docs/ARCHITECTURE.md), [feature list with tests](docs/FEATURES.md), [documentation map and standards](docs/README.md), [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/ENGINES.md](docs/ENGINES.md).

## What it does

- **Speech:** Whisper (Foundry Local) is the only recognizer, for both Ctrl+Alt+Space dictation and always-on **Listen mode**. It runs on the PC and unloads when idle. The wake word (Cortana, Court Anna or myDot) is matched locally; end of speech is decided from the voice-activity signal.
- **Voice:** local Kokoro and Piper voices, with Windows voices as fallback.
- **Workers:** the supervisor starts, messages, resumes, keeps warm and closes background Copilot workers by topic (`dispatch_worker`, `message_worker`, `resume_worker`, `keep_alive`, `close_topic`), with idle parking and session caps.
- **Screen:** `screen_windows` and `screen_look` capture the screen after local redaction (password fields, blocklisted windows, OCR pattern rules).
- **Computer control:** browser and app control by scoped, time-limited grants. Off by default; Ctrl+Alt+K is the kill switch.
- **Privacy:** Ctrl+Alt+P closes the microphone. Logs are encrypted and local.
- **Updates:** staged self-update with health check, automatic rollback and a manual rollback.
- **Editions:** one harness, several engine and persona combinations (see `docs/ENGINES.md`).

## Install on a new machine

```powershell
.\Install-MyDot.ps1            # -DryRun shows the plan; -SkipModels, -WithKeywordSpotter, -NoStartup, -GitHubLogin <name>, -InstallRoot <folder>
```

It installs the .NET Desktop Runtime, Node.js, Git and GitHub CLI (winget), checks Edge, clones the repository, installs a private .NET SDK, runs `npm install`, builds the app, downloads the voice and speech models, installs the Windows OCR language pack (one UAC prompt), and creates the Start Menu shortcut and startup entry. You still sign in yourself (`gh auth login`) and set up your own Copilot MCP servers and skills. Not installed: Edge online voices, Chatterbox, the Claude edition (`scripts\Setup-Edition.ps1`). Written but not yet verified on a clean machine.
## Build

For developers who already have the tools. Requires the .NET SDK (Windows) and Node.js.

```powershell
npm install
npm test
dotnet build MyDot.csproj -c Release
```

## Version control (check-in / check-out)

Source history lives in git (public origin on GitHub: https://github.com/johnjhusband/my.com). `Git-Helper.ps1` in the project root wraps the common actions; it never touches `data\`.

```powershell
.\Git-Helper.ps1 checkpoint "0.15.1: rollback support"   # check in: commit all source changes + checkpoint/<timestamp> tag
.\Git-Helper.ps1 tag v0.15.1 "installed"                 # after the release is installed
.\Git-Helper.ps1 list                                    # version tags, recent checkpoints, recent commits
.\Git-Helper.ps1 restore v0.14.1                         # check out: export that version's source to ..\myDot-restore-v0.14.1 (safe default)
.\Git-Helper.ps1 restore v0.14.1 -InPlace                # safety checkpoint first, then switch this folder to a restore/... branch
git switch main                                          # return from an in-place restore
```

**Check in after every finished chunk of work** (each implemented piece of code or worker task), not once a day; tag at each release. Add `-Push` to `checkpoint` or `tag` to also push to origin. Source history is separate from the rollback feature: known-good **binary** copies of installed builds are kept under `data\` (local only), while git holds the **source** for every version. To rebuild an old version, restore its tag and run the Build steps above.

See `CONTRIBUTING.md` for the worker release flow.

## Maintenance commands

All are read-only unless stated; none runs automatically.

- `myDot.exe --prune-sessions [--days N] [--state-dir PATH]` lists Copilot session folders under `~\.copilot\session-state` older than N days (default 30, minimum 7) that myDot does not reference and no running process is using. **Dry run only.** Add `--apply` to delete exactly that list.
- `myDot.exe --memory-report [--days N] [--out FOLDER]` reads `data\telemetry` and writes `memory-report.md`: copilot-runtime memory against live worker sessions and the estimated MB per extra session.

## Rollback after a bad update

Each update keeps the previous app as a known-good copy under `data\updates\known-good` (newest 3). A watchdog in `runtime\apply-update.ps1` rolls back automatically if a new version does not report healthy within 120 s, crashes or hangs, or crashes 3 times in 5 minutes, and blocks that version. If myDot will not start, double-click `Rollback-MyDot.cmd` (or run `.\Rollback-MyDot.ps1 -List` / `-Latest` / `-Version 0.15.0`). When it runs, use Settings > Roll back to previous version. `-Unblock <version>` allows a blocked version again. Only `app\` and `data\updates\` are touched.

## Privacy

Listening logs, conversation history, encryption/DPAPI key material, inbox, worker workspaces, voices, models, TTS environments and settings files live under `data\` and are **local only**. They are git-ignored and are never part of this repository.

## Licence

No licence has been chosen. The repository is public to read (https://github.com/johnjhusband/my.com), but the code is **not open source**: all rights are reserved and no permission to use, copy, modify or distribute it is granted. "Cortana" is the name of a retired Microsoft product and a Microsoft trademark; it is used here only as a personal persona name and implies no affiliation with or endorsement by Microsoft. Third-party models and runtimes used locally have their own licences (see `ThirdPartyNotices.txt`; model sources are listed in `data\voices\SOURCES.md`, which stays local).
