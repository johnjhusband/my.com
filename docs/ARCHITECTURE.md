# myDot architecture guide

Structure: arc42 (12 sections). Diagrams: C4 model (context, container, component), written as Mermaid so they render on GitHub and diff as text. Version described: 0.16.x. Older design reasoning is in `SOURCE-PROMPT.md` (local, historical); this guide describes how the code works now.

## 1. Introduction and goals

myDot is a Windows desktop voice and text **supervisor**. One assistant (default persona "Cortana") talks to one user, answers quickly, and delegates larger work to background AI **workers** that it supervises and reports on.

| Goal | Meaning |
|---|---|
| Voice first, privacy first | Always-on listening is on by default but visibly stated, one hotkey closes the microphone, speech recognition is local, logs are encrypted and local. |
| Supervisor, not executor | The supervisor only coordinates (read-only file tools, worker tools, voice, listening, screen). Workers do the work under approval rules. |
| Safe self-update | The app can ship new versions of itself without being able to brick itself (staged install, health check, rollback). |
| Engine-neutral | The harness runs on more than one AI engine (GitHub Copilot, Claude Agent SDK) as separate editions. |

Stakeholders: the user (one person per install), workers (AI sessions), the maintainer (a developer or a development worker).

## 2. Constraints

- Windows 10 (build 19041) or 11, x64. WinForms on .NET 10 (framework-dependent, so the .NET Desktop Runtime is a prerequisite). Node.js on PATH runs the coordinator.
- No OpenAI or Anthropic API keys and no BYOK endpoints. AI access goes through the user's GitHub Copilot sign-in (or the user's own Claude Code login in the Claude edition).
- Speech recognition is Whisper through Foundry Local only. Audio is never uploaded for recognition.
- The repository is public: no personal data, local paths or secrets are committed. `data\` is git-ignored.
- Updates never force an install while work is in progress.

## 3. Context and scope (C4 level 1)

```mermaid
flowchart LR
  user([User]) -- speaks, types, hotkeys --> myDot[myDot<br/>Windows app + Node runtime]
  myDot -- speaks, shows chat --> user
  myDot -- prompts, tool calls<br/>GitHub sign-in --> copilot[(GitHub Copilot service)]
  myDot -- optional Claude edition --> claude[(Claude Agent SDK)]
  myDot -- downloads at install --> hosts[(GitHub releases, Hugging Face,<br/>NuGet, npm, winget)]
  myDot -- drives, with consent --> targets[Browser (Edge), Windows apps,<br/>screen capture]
  myDot -- reads --> connectors[Microsoft connectors<br/>via the user's Copilot MCP config]
```

Everything left of the arrows to services is user-visible. Raw microphone audio, listening logs and conversation history stay on the PC.

## 4. Solution strategy

- Two processes with a narrow, line-delimited JSON protocol: a WinForms **app** (UI, audio, voice, updates, privacy) and a Node **runtime** (the AI supervisor, workers, tools). The app owns everything that touches the user's hardware; the runtime owns everything that talks to an AI engine.
- Everything that decides policy is a small pure function with a fake-driven test (`runtime\lifecycle.mjs`, `WakeWord`, `EnergyVad`, `UpdateSafety`), so it is testable without audio, network or a live model.
- The engine is behind one contract (`engine\contract.mjs`). Shared code never imports an engine SDK.
- Recovery never depends on the thing being replaced: rollback logic lives outside `app\`.

## 5. Building block view

### 5.1 Containers (C4 level 2)

```mermaid
flowchart TB
  subgraph PC[User's PC]
    subgraph App["myDot.exe (.NET 10 WinForms, app\\)"]
      UI[UI and conversation]
      Listen[Listening pipeline]
      Voice[Voice output]
      Screen[Screen capture and redaction]
      Upd[Update installer hook and health]
    end
    subgraph RT["Node runtime (runtime\\host.mjs)"]
      Host[Coordinator host]
      Eng[Engine adapter engine\\*]
      Ctl[Computer control runtime\\control]
    end
    Data[(data\\ settings, logs, models, updates)]
    Foundry[Foundry Local Whisper]
    Apply[apply-update.ps1 and rollback]
  end
  UI <-- stdin/stdout JSON lines --> Host
  Listen --> Foundry
  Host --> Eng
  Eng -- SDK --> Svc[(AI service)]
  Host --> Ctl
  App --> Data
  Host --> Data
  Upd --> Apply
  Apply --> Data
```

### 5.2 App components (C#, repo root)

| Area | Files | Responsibility |
|---|---|---|
| Shell and UI | `Program.cs`, `MainForm*.cs`, `ConversationView.cs`, `ConversationStore.cs`, `Markdown.cs`, `AppTheme.cs`, `ComposerSettings.cs`, `WindowPreferences.cs`, `SingleInstanceActivation.cs` | Window, tray, conversation rendering, composer, one-instance rule. |
| Runtime link | `RuntimeBridge.cs`, `ProcessTree.cs` | Starts `node.exe runtime\host.mjs <root>` inside a kill-on-close job object, exchanges JSON lines, reports runtime memory. |
| Listening | `ListeningController.cs`, `ListeningVad.cs`, `WakeWord.cs`, `WakeDelivery.cs`, `KeywordVote.cs`, `MeetingMonitor.cs`, `ListeningLog.cs`, `ListeningSettings.cs`, `MainForm.Listening.cs` | Capture, voice-activity detection, local Whisper, wake matching, request collection, meeting policy, encrypted log, privacy state. |
| Speech to text | `Speech.cs`, `SpeechProfiles.cs`, `SpeechChecks.cs`, `SpeechResidency.cs`, `DictationChunker.cs`, `MicrophoneEndpoint.cs` | Whisper via Foundry, idle unload with buffering, long-dictation chunking, input level. |
| Voice output | `Voice.cs` | Text clean-up, chunking, pipelined synthesis (Kokoro, Piper, Windows; all local), playback and stop rules. |
| Screen | `ScreenLook.cs`, `ScreenRedaction.cs`, `MainForm.Screen.cs` | Capture, local redaction, OCR, window blocklist. |
| Control UI | `MainForm.Control.cs` | Consent dialog, activity feed, kill switch for computer control. |
| Updates | `SoftwareUpdate.cs`, `UpdateSafety.cs`, `StartupRegistration.cs` | Staged install trigger, healthy marker, rollback launch, sign-in startup entry. |
| Operations | `Telemetry.cs`, `MemoryReport.cs`, `SessionPrune.cs`, `ClipboardInbox.cs`, `WorkerSettings.cs`, `Edition.cs`, `EditionWake.cs`, `engine\copilot\CopilotAuthSettings.cs` | Hang and memory telemetry, maintenance commands, paste inbox, worker settings, edition identity, sign-in pin. |
| Private-information filter | `GlinerModel.cs`, `PrivacyHelper.cs`, `PrivacyFilter.cs`, `MainForm.Privacy.cs` | Local GLiNER ONNX model, run in a separate helper process (`myDot.exe --privacy-helper`, one JSON line per request over stdin/stdout, exits when the app closes), replaces private items before text, attachments, transcripts and screenshot OCR text leave the laptop; never throws to callers (hold and send-as-is), idle unload, Settings switch. |
| Self-tests | `SelfTests.cs`, `PrivacySelfTests.cs`, `ListeningSelfTests.cs`, `SpeechEconomySelfTests.cs`, `ScreenSelfTests.cs`, `TelemetrySelfTests.cs`, `EditionSelfTests.cs` | `myDot.exe --self-test`, synthetic data only. |

### 5.3 Runtime components (Node, `runtime\` and `engine\`)

```mermaid
flowchart LR
  host[host.mjs<br/>commands, ledger, tools, worker run] --> core[core.mjs<br/>prompts, tool specs, approvals, file tools]
  host --> life[lifecycle.mjs<br/>warm/parked policy]
  host --> cont[continuity.mjs<br/>request journal]
  host --> act[activity.mjs]
  host --> comp[compliance.mjs]
  host --> files[files.mjs, inbox.mjs, listening.mjs, screen.mjs]
  host --> rel[release.mjs<br/>stage_mydot_release]
  host --> load[engine/load.mjs]
  load --> copilot[engine/copilot]
  load --> claude[engine/claude]
  load --> fake[engine/fake]
  host -.only when enabled.-> ctl[control/controller.mjs<br/>consent, guard, cdp, uia]
```

- `host.mjs` is the coordinator: reads commands from the app, keeps the task **ledger** (`data\tasks.json`), runs supervisor and worker sessions, exposes the supervisor tool set, and emits events (`message`, `task`, `auth`, `worker-lifecycle`, `ready`).
- `core.mjs` holds the supervisor prompt, the fixed coordinator tool allow-list, approval rules and read-only file tools.
- Engines implement `engine\contract.mjs` (start, create/resume session, send, abort, permission requests, transcripts, auth state). Editions select an engine and persona through `engine\<name>\edition.json`.

### 5.4 Supervisor tool set (20 coordinator tools)

Workers: `dispatch_worker`, `message_worker`, `resume_worker`, `keep_alive`, `close_topic`, `cancel_worker`, `task_status`, `set_worker_title`, `update_mydot`. Files: `read_file`, `list_directory` (under `data\` only `inbox` and `workspaces` are readable). Voice: `list_voices`, `set_voice`, `speak_sample`, `list_harnesses`. Listening: `listening_status`, `listening_read`, `listening_pause`, `listening_resume`, `listening_delete`. Registered separately: `screen_windows`, `screen_look` (screen), and the computer-control tools only when enabled.

## 6. Runtime view

### 6.1 A spoken request

```mermaid
sequenceDiagram
  participant U as User
  participant L as ListeningController
  participant W as Whisper (Foundry)
  participant M as MainForm
  participant H as host.mjs
  participant S as Supervisor session
  U->>L: speech
  L->>L: VAD ends the segment
  L->>W: transcribe (local)
  W-->>L: text
  L->>L: wake match, collect the rest of the request
  L->>M: OnWake(request)
  M->>H: submit (JSON line)
  H->>S: send
  S-->>H: reply (and tool calls)
  H-->>M: message event
  M->>U: chat text and spoken reply
```

### 6.2 Listening pipeline

1. WASAPI capture is opened only in the Listening state, with the Windows input level held at 100%.
2. `EnergyVad` (20 ms frames, adaptive noise floor) closes a segment when speech falls 20 dB below the segment's own speech peak, so steady room noise cannot hold it open. A 600 ms hangover and a 15 s cap bound it.
3. A bounded queue (8, drop oldest) feeds one below-normal-priority worker thread running local Whisper.
4. `WakeTracker` matches the wake name at sentence start (fuzzy and phonetic forms), opens the request, and appends continuation segments until the gap since the true end of speech exceeds the request-end pause (default 2.5 s; a request ending in `.`, `?` or `!` is submitted sooner; noise deferral is capped at 6 s).
5. After a reply, a follow-up window (default 30 s) accepts the next segment without the wake name.
6. Every segment is written to the encrypted listening log. Log text is data, never a request.
7. Privacy, lock, sleep, pause, meeting policy, or dictation cancel an open request; nothing is sent.

States: Listening, Private, Paused, In meeting (private), Dictating, No mic, Off. Whisper unloads after 10 idle minutes while audio is buffered, so a wake word after the pause is not lost.

### 6.3 Worker lifecycle

```mermaid
stateDiagram-v2
  [*] --> running: dispatch_worker / resume_worker
  running --> idle_warm: turn ends and keep_alive set and caps allow
  running --> parked: turn ends (result-ready / failed)
  idle_warm --> running: message_worker (session.send)
  idle_warm --> parked: close_topic, 20 min idle, cap (LRU)
  parked --> running: resume_worker (resumeSession from disk)
```

- **Running** sessions count against the running cap (4). **Idle-warm** sessions keep the model session open for follow-ups; at most 3 warm and 6 live, least recently used parked first (`data\worker-settings.json`). **Parked** sessions are disconnected but resumable from their saved session id.
- One `TurnTracker` listener per session handles every turn; the first turn is not special.
- The supervisor owns every transition through its tools; the user never has to click a button (the UI Resume button calls the same `resumeWorker` function).
- After an app restart, workers that were running are resumed automatically; warm sessions are normalised to result-ready (never auto-resumed).
- A `workerKinds` registry in `host.mjs` (`start`, `deliver`, `park`) is the only path the tools use to reach a worker; only the SDK-session kind (`copilot-cli`) exists.

### 6.4 Software update

```mermaid
sequenceDiagram
  participant S as Supervisor
  participant D as Dev worker
  participant R as release.mjs
  participant A as App (SoftwareUpdate)
  participant P as apply-update.ps1
  S->>D: update_mydot(request)
  D->>R: stage_mydot_release
  R->>R: checks, tests, build into stage folder
  R-->>A: pending.json
  A->>A: wait until idle (no listening, transcription, requests, workers)
  A->>P: launch installer outside the runtime job
  P->>P: move app\ to known-good, copy stage, relaunch
  P->>P: watchdog 120 s + 5 min
```

### 6.5 Rollback

The new build writes `data\updates\healthy.json` only once the window is shown, the runtime is ready, listening has decided its state and the supervisor model has answered a one-word check for this version (`model-verified.json`). A hard model failure writes `health-failure.json` and the watchdog rolls back immediately, recording the reason. The watchdog also rolls back automatically when healthy is not reported in 120 s, on an early exit, on a hang, or after three crashes in five minutes; the failed version is added to `blocked-versions.json`. Staging itself requires a hidden launch proof with the real engine (`runtime\launch-proof.mjs`, run by `release.mjs`). Manual routes: Settings > Roll back, or `Rollback-MyDot.cmd` when the app will not start. The installer verifies every SHA-256 of a known-good copy before restoring it. Only `app\` and `data\updates\` are touched. The supervisor's `read_file` and `list_directory` may read myDot's whole own data folder (status, updates, logs, settings, ledger, workspaces) so it can inspect itself; blocked are `data\copilot`, `data\listening` (use `listening_read`) and credential or key files (`key.bin`, `*.key`, names containing token, secret, credential or password).

## 7. Deployment view

```
<install root>\
  app\myDot.exe        published build (replaced by updates)
  runtime\  engine\    Node sources (shared, run from the install root)
  node_modules\        @github/copilot-sdk and its runtime package
  .tools\dotnet\       private .NET SDK (used to build updates)
  scripts\ docs\ *.ps1 install, edition, rollback and git helpers
  data\                everything local (never in git)
```

`Install-MyDot.ps1` builds this on a new PC. `data\` holds: `settings.json` family (`listening-settings.json`, `voice-settings.json`, `speech-settings.json`, `worker-settings.json`, `window-settings.json`, `composer-settings.json`, `startup-settings.json`, `control-settings.json`, `copilot-auth.json`, `screen-blocklist.json`, `privacy-settings.json`), `conversation.json`, `tasks.json`, `continuity.json`, `listening\` (encrypted daily logs), `inbox\` (pastes, screenshots), `workspaces\` (worker folders), `voices\`, `speech\` (models), `models\gliner\` (private-information model, installer-downloaded), `telemetry\`, `updates\` (`pending.json`, `healthy.json`, `blocked-versions.json`, `known-good\`), `app-status.json`, `listening-status.json`, `compliance.jsonl`.

Editions each have their own root and `data\` (see `docs\ENGINES.md`).

## 8. Cross-cutting concepts

- **Single instance and startup:** per-edition mutex and activation pipe; the startup entry is a registry Run value.
- **Process hygiene:** the runtime runs in a kill-on-close job object; the updater runs outside it and leaves the app directory before replacing it (a guard test protects this).
- **Persistence:** JSON files written atomically or by a coalescing background writer; no database.
- **Telemetry:** local only, numbers and ids, no text; hang watchdog, memory samples, lifecycle events; 7 days or 100 MB.
- **Host compliance flags:** replies are checked against the standing conversation rules; only rule names and ids are logged.
- **Voice rules:** replies are spoken complete; typing never stops speech; lists are spoken in order.

## 9. Architecture decisions

| Decision | Reason |
|---|---|
| Two processes with JSON lines | Keeps the AI SDK out of the UI process; the app survives runtime crashes and restarts the runtime. |
| Supervisor with fixed tools, workers do the work | Limits the blast radius of the always-listening assistant. |
| Whisper (Foundry) only | One recognizer to maintain; Parakeet was removed in 0.16.3. |
| Own idle timer for warm workers, not the SDK's server-wide timeout | Per-worker control and keep_alive overrides. |
| Raw DevTools Protocol for the browser, not Playwright | No dependency, no access to the user's profile, no screenshots or cookies reachable. |
| Rollback outside `app\` | Recovery cannot depend on the build being replaced. |
| `package-lock.json` untracked | The local lockfile pins an internal package feed; scripts use `npm install`. |
| Headless CLI per task and SDK sub-agents not built | They cannot be messaged or approved like a session; the `workerKinds` seam allows another kind later. |

## 10. Quality requirements

| Quality | Scenario | Evidence |
|---|---|---|
| Privacy | Hotkey closes the microphone within one action; lock/sleep forces private | `ListeningSelfTests`, manual |
| Reliability | A bad update is undone with no user action | `tests\rollback-selftest.ps1` |
| Responsiveness | A finished wake sentence reaches the supervisor in about 2-3 s | `ListeningSelfTests` (collection and delivery); timings measured in 0.16.5 and 0.16.6 |
| Memory | Warm and live sessions are capped; runtime memory is sampled | `tests\lifecycle.test.mjs`, telemetry |
| Safety | Computer control refuses without a grant; credentials and irreversible actions are guarded | `tests\control.test.mjs` |

## 11. Risks and technical debt

- Real-device behaviour (live microphone, real Copilot sessions, real Kokoro audio) is exercised by hand, not by CI.
- The listening log is readable by the same Windows user.
- Screen redaction is rule-based plus the local GLiNER model on the OCR text; private content that neither recognises, or that is only in the image and not in text, is not redacted. The model runs in its own helper process, so a native crash or hang in it (or killing it) gives only a failure the app shows (the message is held); the next use starts a fresh helper, and its memory is returned to the system when it exits. Office and binary attachments are not checked.
- The installer has not been run on a clean machine.
- `tests\integration.mjs` needs a live Copilot sign-in and is not part of `npm test`.

## 12. Glossary

| Term | Meaning |
|---|---|
| Supervisor | The conversational AI session that answers the user and calls coordinator tools. |
| Worker | A background AI session doing delegated work. |
| Topic | A short slug naming a subject so a worker can be reused. |
| Warm / parked | A worker session that is open and idle / disconnected but resumable. |
| Edition | A named engine plus persona with its own folder and `data\`. |
| Known-good | A saved, hash-checked copy of a previously healthy `app\`. |
| VAD | Voice-activity detection: deciding whether audio is speech. |

## Build and release

Build: `dotnet build MyDot.csproj -c Release` (0 warnings expected), `npm test`, `myDot.exe --self-test`. Release: bump `<Version>` in `MyDot.csproj` and `version` in `package.json` together, commit, then `stage_mydot_release` (checks, tests, build, stage); the app installs when idle and relaunches. Tag after the install is confirmed. Rules are in `CONTRIBUTING.md`.
