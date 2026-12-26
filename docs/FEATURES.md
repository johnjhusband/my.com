# myDot feature list

Each feature states what it does, how to use it, and how to test it: manual steps, and the automated test that covers it. Manual steps use no special tools. Automated tests:

- `npm test` runs the Node tests in `tests\*.test.mjs` (including the rollback scenarios).
- `myDot.exe --self-test` runs the C# self-tests and writes `data\self-test.json` (synthetic data only, no audio, no microphone).
- "Not automated" means only a person can check it (real microphone, real speakers, real AI service).

Architecture: `docs\ARCHITECTURE.md`. Plain-language use: `docs\USER-GUIDE.md`.

## A. Conversation and supervisor

**F-01 Typed conversation.** What: chat with the supervisor in the Conversation tab; answers appear as shaded blocks, with `You`, `Cortana` and `System` labels; long or system items collapse. Use: type in the box, Enter sends, Alt+Enter adds a line; "Show all" or "Hide details" switches density. Test manual: send "hello", confirm one You and one Cortana block, toggle Hide details. Automated: self-test `CheckConversationView`, `CheckIncrementalView`, `CheckComposer`; `tests\core.test.mjs` (supervisor prompt and queue).

**F-02 Supervisor rules.** What: the supervisor answers briefly, asks one question at a time, never instructs the user, reuses workers by topic, and is checked by host compliance flags. Use: automatic. Test manual: ask a multi-part question and confirm one question back. Automated: `tests\core.test.mjs` (prompt-presence tests), `tests\compliance.test.mjs`.

**F-03 Persistence and restart recovery.** What: requests are journalled before dispatch; after an app or runtime restart unfinished requests and running workers are resumed without a duplicate. Use: automatic. Test manual: close the app during a worker task, reopen, confirm the task continues. Automated: `tests\core.test.mjs` (continuity, restart, recovery), `tests\lifecycle.test.mjs` (auto-resume after restart); self-test `CheckContinuity`.

**F-04 Paste and attachments.** What: pasted images and files become inbox attachments the supervisor can see. Use: Ctrl+V into the message box. Test manual: paste a screenshot and ask what it shows. Automated: self-test `CheckClipboardImages`; `tests\core.test.mjs` (pasted attachments).

**F-05 Copilot sign-in pin.** What: the runtime uses one named GitHub account's token for Copilot (never stored), with plain messages when it is missing. An install with no pin file is migrated once: the only signed-in `gh` account, or the single Enterprise Managed account (login contains `_`), is written to `data\copilot-auth.json`; an existing file is never overwritten. With no pin and no unambiguous account, start-up shows a plain error ("No GitHub account is chosen for Copilot...") instead of using whichever account `gh` has active. Use: Settings > Copilot sign-in account (letters, digits, `-` and `_`; pasted spaces are ignored); sign in with `gh auth login`. Test manual: set an unknown account and read the System message. Automated: `tests\copilot-auth.test.mjs` (missing/empty pin, upgrade migration, ambiguity); self-test (sign-in settings).

**F-05a Supervisor model check.** What: once per installed version the app asks the supervisor model for a one-word reply (no tools, no user data) before it reports itself healthy. A hard failure (model/account unavailable) writes `data\updates\health-failure.json` and the watchdog rolls the update back at once (F-51); a timeout or network error only shows a notice and is retried next start. Status: `modelCheck` in `app-status.json`. Use: automatic. Test manual: none on a working install. Automated: `tests\model-check.test.mjs`, `tests\rollback-selftest.ps1` Scenario 10; self-test `CheckUpdateSafety`.

**F-05b Release launch proof.** What: `stage_mydot_release` starts the built app hidden in a throwaway folder with the real Copilot engine and the live pinned account (no window, no global shortcuts of the live app) and refuses to stage unless the supervisor model answers. Use: automatic when staging. Test manual: stage a release and read the progress text ("Launch proof passed"). Automated: `tests\model-check.test.mjs` (proof decision and root setup); the real run needs the live sign-in and is not part of `npm test`.

## B. Workers

**F-10 Dispatch and track workers.** What: `dispatch_worker` starts a background AI worker with a human title; `task_status` lists and details workers; `set_worker_title` renames; `cancel_worker` stops. Use: ask for a large task; ask "what are the workers doing?". Test manual: dispatch a small research task, see it in Workers, cancel one. Automated: `tests\core.test.mjs` (titles, task_status, dedupe), `tests\engine.test.mjs` (dispatch on the fake engine).

**F-11 Message a running or warm worker.** What: `message_worker` sends a follow-up to a running worker or to an idle-warm one (delivered on the open session). A parked worker returns a clear instruction to resume it. Use: "tell the research worker to also check X". Test manual: as above while it runs. Automated: `tests\lifecycle.test.mjs` (fake-session host).

**F-12 Resume a parked worker.** What: `resume_worker(id, text)` reopens a finished worker's saved session with a follow-up. The same function backs the Resume button. Use: ask for more on a finished topic. Test manual: finish a worker, ask for a follow-up, see the same title continue. Automated: `tests\lifecycle.test.mjs` ("UI button and supervisor tool share one resume function", host harness).

**F-13 Keep warm and close topic.** What: `keep_alive(id, minutes?)` keeps a worker's session open after its turn (state `idle-warm`); `close_topic(id)` parks it at once. Warm workers park after 20 idle minutes, at most 3 warm and 6 live (LRU first; `data\worker-settings.json`). Use: automatic by supervisor ("that topic is done" closes). Test manual: Workers list shows `idle-warm`. Automated: `tests\lifecycle.test.mjs` (caps, idle expiry, turn tracker, close, shutdown).

**F-14 Worker approvals.** What: worker actions that need permission appear under Approvals, single-use, scoped to one task, expiring closed. Use: Allow or Deny in the Approvals tab. Test manual: dispatch a task that writes a file with allow-all off. Automated: `tests\core.test.mjs` (approvals).

**F-15 Worker limits.** What: running cap (default 4), allow-all toggle. Use: Settings > Worker limits. Test manual: change the limit, restart runtime. Automated: self-test `CheckWorkerLimits`; `tests\core.test.mjs` (allow-all).

**F-16 Live activity.** What: redacted log of worker activity, recency and stalled-worker flags. Use: Workers tab; supervisor checks it. Test manual: watch a running worker's feed. Automated: `tests\core.test.mjs` (activity log).

## C. Speech input

**F-20 Push-to-talk dictation.** What: Ctrl+Alt+Space records, local Whisper transcribes into the message box; recordings over 28 s are cut at quiet points and joined, up to 10 minutes. Use: press the hotkey, speak, stop (auto-sends if the option is on). Test manual: dictate a 40 s paragraph and compare the text. Automated: self-test `CheckDictationChunker` (synthetic 5.5 min file), `CheckGain`; typing and Esc rules in `tests\typing-speech.test.mjs`.

**F-21 Always-on listening.** What: with listening on, speech is cut into segments by VAD, transcribed locally, matched for the wake word and logged. States Listening, Private, Paused, Meeting, Dictating, No mic, Off are always shown. Use: first launch, accept the recording notice. Test manual: say "Cortana, what time is it" and see the request appear as `[heard]`. Automated: self-test `CheckVad`, `CheckController`, `CheckLog`, `CheckMeetingPolicy`. Not automated: real microphone and room noise.

**F-22 Wake word.** What: Cortana, Court Anna or myDot at the start of a sentence (with many mis-hearings accepted, false matches such as "Anna is here" rejected); a bare name arms the next segment; a follow-up window accepts the next sentence without the name. Use: speak. Test manual: try "Hey Cortana, ...", then a follow-up without the name. Automated: self-test `CheckWake`, `CheckWakeVote`.

**F-23 Request collection and end of speech.** What: a wake request stays open and appends continuations until the pause since true end of speech passes the request-end setting; a complete sentence is delivered in about 2-3 s; noise cannot delay it past a cap. Use: speak a long request with a pause; speak a short one. Test manual: time the delivery of a short sentence. Automated: self-test `CheckRequestCollection`, `CheckVad`.

**F-24 Privacy mode.** What: Ctrl+Alt+P closes the microphone (not just mutes), discards queued audio, persists; lock and sleep force it. Use: hotkey or banner button. Test manual: press it, banner reads PRIVATE, say the wake word, nothing happens. Automated: self-test `CheckController` (state rules). Not automated: the real device handle.

**F-25 Meeting policy.** What: detects Teams, Zoom or Webex holding an active capture session; default listens only with positive recording evidence. Use: Listening settings > In meetings. Test manual: start a call and read the banner. Automated: self-test `CheckMeetingPolicy`. Not automated: a live call.

**F-26 Whisper residency.** What: the speech model unloads after idle minutes (default 10) while audio is buffered; reloads on the next speech. Use: Listening settings. Test manual: leave idle, then speak. Automated: self-test `CheckMemoryResidency`, `CheckResidency`.

**F-26b Private-information filter.** What: before anything goes to the online model, a local GLiNER model (Apache-2.0, ONNX on the CPU, about 0.7 GB while loaded) that runs in a separate helper process (`myDot.exe --privacy-helper`) so a crash in it cannot close myDot replaces private items (names, emails, phones, addresses, passwords, keys, card and ID numbers, health details) with placeholders such as [EMAIL] in typed and pasted text, plain-text attachments, dictation and listening transcripts, and, through the screenshot detector seam, in the OCR text of screenshots. Only the user's own outgoing text is checked, never the assistant's replies. Pronouns and other common words (I, we, you, he, status) are never replaced, and loosely defined labels (person, username, medical condition, medication) need a higher score (0.4, or 0.5 for a single non-person word). Rule checks stay with the existing compliance checks. If the model cannot load, crashes or takes over 30 s, the app shows the reason, holds the message and offers to send it as-is. The model unloads after 10 idle minutes. Use: Settings > Remove private information before sending (local model) (on by default); the status line shows Off, Ready, Loading, Active or Failed. Office and binary attachments are not checked. Test manual: type a fake email address and confirm the sent text shows [EMAIL]; rename the model folder and confirm the hold message; end the helper process (a second myDot.exe with --privacy-helper) in Task Manager and confirm myDot keeps running and the next message works. Automated: self-test `PrivacySelfTests` (fake model for failure, timeout, switch and idle; stand-in helper processes for load failure, early exit, mid-check crash with recovery, and a hung helper killed by Cancel; real model through the real helper when installed).

**F-27 Encrypted listening log.** What: transcripts are sealed per record (AES-256-GCM, key protected by DPAPI), kept 365 days, deletable. Use: Listening settings, or ask the supervisor to read a day or to delete logs (deleting always opens an app dialog the user must answer; the model cannot confirm it). Test manual: delete today's log and confirm it is empty. Automated: self-test `CheckLog`; `tests\listening.test.mjs` (read chunking, untrusted wrapping).

## D. Speech output

**F-30 Spoken replies.** What: replies are spoken complete (lists in order, quotes and acronyms handled); typing never interrupts. Voices: Kokoro, Piper, Windows; all local, no reply text leaves the machine. Use: Voice on; Settings > Voice for voice, speed, volume. Test manual: Test voice button; ask for a numbered list. Automated: self-test `CheckVoice`, `CheckVoiceEngine`, `CheckSpokenLists`, `CheckNoWordsDropped`, `CheckSpeechPipeline`; `tests\typing-speech.test.mjs`. Not automated: how it sounds.

**F-31 Stop speaking.** What: Stop button, Esc or Ctrl+Alt+S ends speech. Use: any of the three. Test manual: start a long reply and stop it. Automated: `tests\typing-speech.test.mjs`; self-test `CheckVoiceEngine`.

**F-32 Startup greeting.** What: one spoken greeting per start. Use: setting in Voice. Test manual: restart. Automated: self-test `CheckGreeting`.

## E. Screen and computer

**F-40 Screen look.** What: `screen_windows` and `screen_look` capture the screen or one window after local redaction (password boxes by UI Automation, window blocklist, OCR pattern rules, plus the private-information model, F-26b); only the redacted image leaves. Use: "look at my screen". Test manual: open a page with a fake password and confirm it is black. Automated: `tests\screen.test.mjs`; self-tests `CheckPatterns`, `CheckBlocklist`, `CheckOcrFixture`, `CheckPasswordWindow`, `CheckDetectorsAndSeam`.

**F-41 Computer control (off by default).** What: scoped, time-boxed grants for a site or app (read or act), visible log, Ctrl+Alt+K kill switch, no credential entry, confirmation for irreversible actions. Use: Settings > Computer control, then grant a scope. Test manual: grant read on a site, ask to click, confirm it refuses; use the kill switch. Automated: `tests\control.test.mjs` (includes a real Edge test, skipped if Edge is absent).

## F. Updates, safety and operations

**F-50 Self-update.** What: a dev worker (`update_mydot`) builds and stages a release; the app installs when idle and relaunches. If a release is already pending, `stage_mydot_release` queues the new one (`data\updates\queued-release.json`); the next runtime start, after the pending release installs, stages it with the same checks and real-engine proof and sends the supervisor a turn saying what installed and what staged. Every runtime start also tells the supervisor the installed version and, when the repository holds a newer built release that is neither pending nor queued, asks it to stage that release through an update_mydot worker without being prompted (once per version pair, `announced-release.txt`) (`tests\queued-release.test.mjs`). Use: ask for a change. Test manual: observe the update status line and the version after relaunch. Automated: `tests\core.test.mjs` (cancelled request cannot stage), self-test `CheckUpdateValidation`.

**F-51 Backlog nudge.** What: plain code (no model) reads open items from `docs\BACKLOG.json`; when the supervisor, all workers and requests are idle, no release is pending, John has been quiet for 10 minutes and no nudge was sent in 30 minutes, the supervisor gets a `[backlog]` turn listing open items and telling it to start the next one (`data\backlog-nudge.json` holds the last time). Use: mark items `done` in the file when finished. Test manual: with an open item and an idle app, a `[backlog]` turn appears. Automated: `tests\backlog-nudge.test.mjs`.

**F-51 Automatic rollback.** What: watchdog rolls back if the new version is not healthy in 120 s, hangs, crash-loops, or reports that its supervisor model is unavailable on first start (immediately, with the reason in `status.json` and the rollback notice), and blocks that version. Use: automatic. Test manual: none recommended on a working install. Automated: `tests\rollback.test.mjs` and `tests\rollback-selftest.ps1` (Scenario 9 guarded by `tests\updater-guard.test.mjs`); self-test `CheckUpdateSafety`.

**F-52 Manual rollback.** What: Settings > Roll back to previous version, or `Rollback-MyDot.cmd` when the app will not start. Use: as named. Test manual: `.\Rollback-MyDot.ps1 -List`. Automated: `tests\rollback-selftest.ps1`.

**F-53 Telemetry.** What: local hang detection, memory samples, lifecycle events; no text. Use: Settings > Open telemetry folder; `myDot.exe --memory-report`. Test manual: open the folder after a minute. Automated: self-test (`TelemetrySelfTests`), `CheckMemoryReport`.

**F-54 Maintenance commands.** What: `--prune-sessions` (dry run unless `--apply`) and `--memory-report`. Use: command line. Test manual: run both. Automated: self-test `CheckPrune`, `CheckMemoryReport`.

**F-55 Startup at sign-in, single instance.** What: registry Run entry; a second launch activates the first. Use: default on (installer `-NoStartup` skips). Test manual: launch twice. Automated: self-test `CheckActivation`; `StartupRegistration` command text is shared with the installer.

**F-56 Window and layout memory.** What: remembers window position and size. Test manual: move, close, reopen. Automated: self-test `CheckWindow`.

## G. Editions, install and engines

**F-60 Editions and engines.** What: Cortana on GitHub Copilot (default) and Claude on the Claude Agent SDK, each in its own folder. Use: `scripts\Setup-Edition.ps1 -DryRun`. Test manual: build a Claude edition folder and sign in to Claude Code. Automated: `tests\engine.test.mjs`, `tests\claude-engine.test.mjs`; self-test (`EditionSelfTests`). Not automated: the real SDK and login.

**F-61 Installer.** What: `Install-MyDot.ps1` sets up a new PC (runtimes, repository, build, npm, models, OCR pack, shortcut, startup entry). Use: run it; `-DryRun` first. Test manual: `-DryRun`; a clean machine run is not done yet. Automated: none (parse check only).

**F-52 Reply checker.** What: after each supervisor turn, plain string checks (`runtime\reply-check.mjs`, no model) test the final reply against John's contract: no praise or apology (rule 7), no ending on a question or offer and no question-card tool (rule 9), prose indented with `>`, bold spans closed and one `COPILOT:` label (rule 28). A failed check only flags: the UI shows a "Reply check" line and rule ids (never the text) go to `data\reply-checks.jsonl`; the reply is not rewritten. No word limit (rule 38). Use: none. Test manual: have the supervisor end a reply with a question and read the Reply check line. Automated: `tests\reply-check.test.mjs`.

## Standing rule for contributors

Any change that adds or changes a feature, dependency, model, setting file or setup step must update this list, the architecture guide when structure changes, the user guide when users see it, and `Install-MyDot.ps1`. Write the feature's manual test and name its automated test here.

### F-53 Local models tab
A tab next to Workers shows the state of the local privacy filter (off, unloaded, loading, loaded idle, loaded working) and, newest first, each privacy check (time, source: typed, dictation, listening, attachment or screenshot, spans replaced, ok or failed) and each supervisor reply checked by the rules checker (pass or the rule ids flagged). It never shows message text or replaced values. Lists keep the last 100 entries.
