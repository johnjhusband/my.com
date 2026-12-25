# Contributing (workers and John)

## Release flow for a worker
1. Branch per release: `git switch -c release/0.15.1` (from `main`).
2. Edit source; bump `<Version>` in `MyDot.csproj` and `version` in `package.json`.
3. Build and test (`npm test`, Release build, `myDot.exe --self-test`).
4. **Check in after EACH finished chunk of work** (every implemented piece of code or worker task, not per day) and **always commit before staging**: `.\Git-Helper.ps1 checkpoint "0.15.1: <what changed>"`. Commit only your own files; never reformat, revert or delete another worker's work.
5. Stage the release (`stage_mydot_release`).
6. **Tag after install** once the app reports the new version: `.\Git-Helper.ps1 tag v0.15.1 "installed"`.
7. Merge to `main` (`git switch main; git merge --ff-only release/0.15.1`) and push with `git push origin main --tags`.

## Documentation and comments
Standards and map: `docs\README.md` (arc42 + C4 for architecture, ISO/IEC/IEEE 26514 style for user docs). Add XML doc comments (`///`) to new public C# types and members and JSDoc to new runtime functions; every source file keeps a short purpose header. Comments describe real behavior.

## Secure development standard (binding on every worker)
Standard: **Microsoft Security Development Lifecycle (SDL), practice "reduce attack surface"**, with input and output handling checked against **OWASP ASVS** (Level 1, Level 2 where the data is sensitive) and error and resource handling following **SEI CERT** secure-coding habits. Why: code that is unused or unmaintained has no function except being attack surface; an optional feature nobody uses is still code that can be exploited, must be patched and misleads the next reader. The rules, all of which a change must satisfy:
1. **No unused code.** No feature, setting, setting key, script, dependency, voice, model, command-line flag, tool or code branch that nothing uses. "Optional" and "might be useful later" are not reasons to keep it; git history keeps what was removed. Before finishing a change, search for what it made unreachable and delete it, with its tests, docs and installer steps.
2. **No dormant network paths.** Network egress exists only for a feature the user actually runs, is named in `docs\ARCHITECTURE.md` section 7, and never carries data the user did not expect to leave. No code that sends text, audio, screens or telemetry anywhere "if enabled later".
3. **Least privilege.** Per-user install, no administrator rights at run time, loopback-only listeners, narrow file and registry access, child processes started with an argument list (never a command string built from input), consent-gated and time-boxed control features.
4. **Validate input at every trust boundary:** bridge and pipe messages, model tool arguments, file paths (resolve, then check containment), URLs, JSON, environment variables, anything that reaches a path, a process argument or a PowerShell string. Reject, do not repair silently.
5. **No untracked or unpinned dependencies.** Every package, model and download is listed in the installer and in `docs\ARCHITECTURE.md`; downloads are verified by hash or signature; no dependency is added for a single convenience.
6. **Errors:** do not swallow an exception that matters; do not put personal text, secrets or file contents in logs or telemetry (counts, sizes and ids only).
7. **Comments, docs and installer stay current** in the same change (see the rule below and "Documentation and comments").
8. **Review:** the whole code base is reviewed against this list when a release adds a feature; findings are recorded with a severity (Critical, High, Medium, Low) and fixed or explicitly accepted with a reason. A worker that finds dead or unsafe code removes or reports it; it never leaves it because it is "not mine" or "harmless".

## Editions and engines
The shared harness runs more than one edition (Cortana on Copilot, Claude on the Claude Agent SDK), each from its own folder with its own `data\`. See `docs\ENGINES.md` and `docs\CLAUDE-ONBOARDING.md`. Engine-specific code stays under `engine\<name>\`; do not edit another edition's engine folder. Run the `Git-Helper.ps1` that sits in your own working folder or worktree, never another checkout's.

## Rules
- **Installer and docs rule (standing):** any change that adds or changes a dependency (winget package, npm or NuGet package, runtime), a downloaded model or voice, a setting or data file the app expects, or a setup step must also update `Install-MyDot.ps1` in the same change, and the docs (`docs\FEATURES.md` always for a feature change; `docs\ARCHITECTURE.md` when structure, data locations or flows change; `docs\USER-GUIDE.md` when users see it), and say so in the commit message. A new machine must still end with a working myDot. There is no automated check; this is on you.
- Never commit `data\`, `app\`, `bin\`, `obj\`, keys, tokens, settings, logs or conversations (`.gitignore` covers them); check `git status` before committing.
- The repository is public at https://github.com/johnjhusband/my.com (personal account). Never change visibility, and no licence file - all rights reserved; do not add one without John's decision. Never commit personal data or local paths.
- Any change touching `runtime\apply-update.ps1`, `runtime\rollback-lib.ps1` or update staging must run `tests\rollback-selftest.ps1`, and Scenario 9 (the updater must not inherit the app directory) must pass before staging. Never remove the `Set-Location`/`[Environment]::CurrentDirectory` lines in `apply-update.ps1`; `tests\updater-guard.test.mjs` fails `npm test` if they or Scenario 9 are missing.
- Checkpoint tags (`checkpoint/<timestamp>`) are cheap save points; version tags (`vX.Y.Z`) mean a shipped build.

## Checking out an older version (John)
`.\Git-Helper.ps1 list`, then `.\Git-Helper.ps1 restore <tag>` exports the source to a sibling folder without changing the current tree. `-InPlace` makes a safety checkpoint first and switches to a `restore/...` branch.

## Rollback
Source history (git) and rollback binaries (known-good installed copies, local under `data\`) are independent: rolling back the app does not change git, and restoring source does not replace the installed binary. After a binary rollback, tag/note the matching source version so the two stay traceable.
