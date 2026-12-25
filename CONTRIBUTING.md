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
