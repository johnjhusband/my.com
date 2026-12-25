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
- Sign-in is the user's own Claude Code login. The harness never reads or stores tokens. It refuses to start when `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN` or a cloud-provider switch is set, because those would override the subscription.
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
2. Engines load by folder name (`engine/load.mjs`); give it a test using the fake or a scripted SDK.
3. Do not touch another engine's folder. Shared changes are coordinated (see `CONTRIBUTING.md`).

## Computer control (backlog B1, off by default)

Code is in `runtime/control/` and is only loaded when `data/control-settings.json` contains `{"enabled": true}` (Settings > Computer control, then Restart runtime). Off, the host registers no control tool and behaves exactly like 0.15.7.

- **Consent:** the user alone grants scopes (a site host or a named app, `read` or `act`, 15 minutes by default, 240 at most), in memory only. No model tool can grant. Kill switch: Ctrl+Alt+K or the KILL button drops every grant, closes the browser and discards in-flight results.
- **Visible:** every action and refusal is shown live in the dialog and logged to `data/control/activity.jsonl`. Typed text is never logged, only its length.
- **Limits:** no screen capture, no credential entry (password, one-time-code and card fields, and whole sign-in forms, are refused), and irreversible-looking actions (send, buy, delete, install...) need a fresh Yes in an app dialog whose default is No. Shells and password managers cannot be granted. Only the app speaks.
- **Browser:** raw Chrome DevTools Protocol to a dedicated Edge started with a throw-away profile, a loopback-only random debug port and an allow-list of four methods (navigate, evaluate, enable, bring to front). Chosen over Playwright because it adds no dependency or browser download, never sees the user's own profile or cookies, and makes screenshots and cookies structurally unreachable. https only (http on loopback for tests). A navigation that leaves the granted host resets the page. The debug port is loopback-only but not secret (any local process can list its pages), so the allow-list guards against the model, not against other software on the same computer. A click or type is refused if the target element changed after the guard checks.
- **Apps:** Windows UI Automation through `uia.ps1` (patterns only, one process's main window, password elements refused).
- **Tests:** `tests/control.test.mjs` uses fakes plus a real Edge against a local test page (skipped if Edge is absent).

## Seeing the screen (backlog B2, on by default)

Tools screen_windows and screen_look (untime/screen.mjs) ask the app to capture the screen or one window. The app checks the capture locally before anything leaves it: UI Automation password fields, a window blocklist, and Windows OCR plus pattern rules (emails, cards, tokens, key prefixes, password: values) are blacked out, and only the redacted image is saved (data/inbox/screens) and handed to the requesting session. Nothing is refused: if the OCR check cannot run (no OCR language) the other checks still apply, the image is sent and the result note says the OCR check did not run. Blocklisted windows are blacked out whole within the screenshot rather than blocking capture. Without a model, anything those rules cannot recognise is not redacted; a local-model detector plugs in later through IRegionDetector in ScreenLook.ExtraDetectors (backlog B3). Optional extra windows to black out: data/screen-blocklist.json with {"block": ["process or title fragment"]}.
