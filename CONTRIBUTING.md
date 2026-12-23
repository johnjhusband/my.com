# Contributing (workers and John)

## Release flow for a worker
1. Branch per release: `git switch -c release/0.15.1` (from `main`).
2. Edit source; bump `<Version>` in `MyDot.csproj` and `version` in `package.json`.
3. Build and test (`npm test`, Release build, `myDot.exe --self-test`).
4. **Check in after EACH finished chunk of work** (every implemented piece of code or worker task, not per day) and **always commit before staging**: `.\Git-Helper.ps1 checkpoint "0.15.1: <what changed>"`. Commit only your own files; never reformat, revert or delete another worker's work.
5. Stage the release (`stage_mydot_release`).
6. **Tag after install** once the app reports the new version: `.\Git-Helper.ps1 tag v0.15.1 "installed"`.
7. Merge to `main` (`git switch main; git merge --ff-only release/0.15.1`) and push with `git push origin main --tags`.

## Rules
- Never commit `data\`, `app\`, `bin\`, `obj\`, keys, tokens, settings, logs or conversations (`.gitignore` covers them); check `git status` before committing.
- The repository is currently private (GitHub Enterprise Managed account policy blocks public); it is intended to go public later from a personal GitHub account once chosen. Never change visibility, and no licence file - all rights reserved; do not add one without John's decision. Never commit personal data or local paths. Never commit personal data or local paths.
- Checkpoint tags (`checkpoint/<timestamp>`) are cheap save points; version tags (`vX.Y.Z`) mean a shipped build.

## Checking out an older version (John)
`.\Git-Helper.ps1 list`, then `.\Git-Helper.ps1 restore <tag>` exports the source to a sibling folder without changing the current tree. `-InPlace` makes a safety checkpoint first and switches to a `restore/...` branch.

## Rollback
Source history (git) and rollback binaries (known-good installed copies, local under `data\`) are independent: rolling back the app does not change git, and restoring source does not replace the installed binary. After a binary rollback, tag/note the matching source version so the two stay traceable.
