# Engines and editions

myDot is one shared harness (Windows app, listening, voice, updater, Node runtime) that can run on more than one AI engine. An **edition** is a named combination of an engine and its personality; each edition runs from its own folder.

| Edition | Engine | Folder | Wake name | Corporate connectors |
|---|---|---|---|---|
| Cortana (default) | `engine/copilot` (GitHub Copilot CLI) | the original install | Cortana, Court Anna, myDot | yes |
| Claude | `engine/claude` (Claude Agent SDK, subscription sign-in) | its own folder | Claude | none |
| fake | `engine/fake` | tests only | n/a | n/a |

With nothing selected the app behaves exactly like 0.15.7: Cortana on the Copilot engine.

## Layout

- `engine/contract.mjs` - the engine contract the shared runtime codes against (start, sessions, send, abort, permission requests, transcripts, auth state).
- `engine/load.mjs`, `engine/edition.mjs` - choose the engine and edition: `--edition` (C#), `MYDOT_EDITION`, `data/edition.txt`, otherwise `cortana`. `MYDOT_ENGINE=fake` is a test-only override.
- `engine/<engine>/edition.json` - names, wake names, single-instance mutex and pipe, startup registry value, Start Menu name, connectors, worker limit, whether listening starts Private.
- `engine/<engine>/index.mjs` - the adapter. SDK-specific code stays here. Shared code must not import an engine SDK.
- `engine/copilot/CopilotAuthSettings.cs` - the Copilot sign-in pin (C#, compiled into the app).
- `Edition.cs`, `EditionWake.cs` - the C# side: edition identity and wake matching for non-default editions.

## Claude engine

- Uses `@anthropic-ai/claude-agent-sdk` (own `engine/claude/package.json`, so the root install is unaffected) with `permissionMode: "default"` and a `canUseTool` callback that routes every permission to myDot's own prompt. Bypass modes are never used.
- Sign-in is John's own Claude Code login. The harness never reads or stores tokens. It refuses to start when `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` or a cloud-provider switch is set, because those would override the subscription.
- `node engine/claude/login-spike.mjs` reports login state (variable names only, no values; `--sdk` also makes one request and prints only the credential source).
- Not exercised in the automated tests: the real SDK, a real login, the network. Tests use a scripted stand-in for the SDK.

## Running two editions

Each edition has its own root with its own `data/` (conversation, settings, listening log, updates, rollback) and `app/myDot.exe`. They share code only through git.

- `scripts/Setup-Edition.ps1 -Target <folder>` builds an edition folder from the committed tree. `-DryRun` prints the plan.
- `scripts/New-EditionShortcut.ps1 -Root <folder>` creates the Start Menu shortcut. It is never run by the build or the tests.
- Identity is separate per edition: single-instance mutex, activation pipe, startup registry value. Cortana's are the 0.15.7 values.
- Updates are never forced; each folder updates itself through the normal staged flow and its own rollback records. Scenario 9 (`tests/rollback-selftest.ps1`) covers the updater.
- Only one edition should own the microphone. The Claude edition is seeded to start Private; Cortana keeps its 0.15.7 listening default.

## Adding an engine

1. Create `engine/<name>/index.mjs` implementing the contract, plus `edition.json` and its prompts.
2. Add it to `engine/load.mjs`; give it a test using the fake or a scripted SDK.
3. Do not touch another engine's folder. Shared changes are coordinated (see `CONTRIBUTING.md`).
