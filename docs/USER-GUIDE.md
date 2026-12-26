# myDot user guide

For people who just want to use myDot. No programming needed. You need a Windows 10 or 11 PC, a microphone (optional, typing works without one) and a GitHub account with Copilot. Each procedure below is a numbered list followed by what you should see; concepts are explained separately from procedures. Developer documentation is in `docs\README.md`.

## What myDot is

myDot is a Windows app you talk to or type to. The assistant ("Cortana" in the default edition) answers you out loud and in a chat window. When a request is bigger than a quick answer, she hands it to a background **worker** (an AI helper), keeps track of it, and tells you when it is done. You can ask what is running at any time.

myDot needs a GitHub account with an active **Copilot** subscription. Your computer does the speech recognition (listening) itself; what you ask for is sent to the AI service to be answered.

## Installing

1. Open PowerShell and run `Install-MyDot.ps1` (it is in the project folder; if you only have the script, run it anywhere, it downloads the rest). It needs internet and takes a while the first time because of the voice and speech models.
2. It installs what myDot needs, builds the app, downloads the voices and the speech model, adds a Start Menu shortcut "myDot" and makes myDot start when you sign in to Windows. It asks for administrator permission once, only to add the Windows text-recognition language pack.
3. Sign in to GitHub yourself, once: run `gh auth login` and use the account that has Copilot. The installer cannot do this for you.
4. Start myDot from the Start Menu. The first time, a **recording notice** appears. Read it and choose *I understand - start listening* (or *Not now*, and listening stays off).

You can run the installer again at any time; steps that are finished are skipped. `-DryRun` shows what it would do.

## Daily use

- **Type:** type in the box at the bottom and press Send.
- **Talk with the hotkey:** hold or press **Ctrl+Alt+Space** to dictate into the box, then send it.
- **Listen mode:** when listening is on, say the wake word followed by your request, for example "Cortana, what time is it?". She also answers to "myDot". Say the whole request in one go; short pauses are fine. After she answers you can keep talking for a few seconds without repeating her name.
- **Stop her talking:** press **Esc**, the STOP TALKING button, or **Ctrl+Alt+S**.
- **Workers:** ask for something large ("research X and write it up"). myDot starts a worker, shows it in the list, and speaks a short note when it finishes. Ask "what are the workers doing?" or "tell the research worker to also check Y". Finished workers can be continued: just ask for more on the same subject. Say "that topic is done" to close one.
- **Approvals:** if a worker needs your permission, it appears under *Approvals*. Nothing risky happens without you.

## Voice and listening

- The banner at the top always says **LISTENING** or **PRIVATE** (or paused, in a meeting, no microphone).
- Speech recognition is Whisper, running on your computer. If the speech model is not loaded yet, typing still works.
- In **Settings > Listening settings** you can change how long myDot waits after you stop talking, the follow-up window, how listening behaves in meetings, delete today's or all listening logs, and read the recording notice again.
- **Settings > Voice** chooses the voice, speed and volume and lets you test it. The default voices are offline; Windows voices are the fallback.

## Privacy

- **Ctrl+Alt+P** goes PRIVATE at any time: the microphone is closed, not just muted. It also goes private when the PC locks or sleeps. Press it again to listen.
- Everything is stored under the `data` folder on your computer: listening log (encrypted), conversation history, settings. None of it is uploaded to the project repository. The listening log is kept for a year at most and you can delete it from Listening settings.
- Audio is transcribed and discarded; it is not kept unless you turn on the debugging option.
- In a detected meeting, listening goes private unless you chose otherwise.
- **Screenshots:** when myDot or a worker needs to look at the screen, the picture is first checked on your computer. Password boxes, card numbers, emails, keys and windows such as password managers or bank sign-ins are blacked out before anything is sent. A small model that runs only on your computer also looks at the text in the picture. This catches what rules and that model can recognise; other private content can still be visible, so keep sensitive windows closed when you ask her to look. If the Windows text-recognition pack is missing, the text check is skipped and she tells you.
- **Computer control** (letting a worker use a browser or an app) is **off by default**. If you turn it on in Settings, you grant each site or app for a short time, you see every action, and **Ctrl+Alt+K** stops everything at once.

## Updating and rolling back

- myDot updates itself in the background. An update installs only when nothing is being heard, transcribed or run, and then it restarts. You are told when an update is ready.
- Every update keeps the previous working version. If a new version fails to start or crashes, myDot goes back to the previous one by itself and will not try that version again.
- To go back by hand: **Settings > Roll back to previous version**. If myDot will not start at all, double-click `Rollback-MyDot.cmd` in the project folder.

## Settings you may want

| Where | What |
|---|---|
| Settings > Listening settings | Wake behaviour, pauses, meetings, logs, privacy shortcut, memory (speech model unloads when idle) |
| Settings > Voice | Voice, speed, volume, spoken replies on/off, greeting at startup |
| Settings > Worker limits | How many workers can run at once |
| Settings > Copilot sign-in account | Which GitHub account Copilot uses |
| Settings > Remove private information before sending (local model) | On by default. Replaces names, emails, phone numbers, passwords, keys and similar items with placeholders on your computer before anything is sent; the line under the status shows whether it is active. The check runs in a separate background process, so even if it crashes myDot keeps running. If it cannot run, myDot holds your message and lets you send it as it is. |
| Settings > Computer control | Off by default; see Privacy |
| Settings > Roll back to previous version | Manual rollback |

## Troubleshooting

- **She does not answer when I speak:** check the banner. PRIVATE means the microphone is closed (Ctrl+Alt+P). "Speech model still loading" means wait a moment. "NO MIC" means Windows has no microphone available or blocked access: Settings > Privacy & security > Microphone.
- **"GitHub account ... is not signed in":** run `gh auth login` as the account named in the message.
- **Nothing is spoken:** check Voice on, volume, and that the default Windows output device works. Voices are downloaded by the installer; if you used `-SkipModels`, only Windows voices exist.
- **Screenshot check says it did not run:** install the Windows OCR language pack (Settings > Time & language > Language & region > your language > Language options).
- **The hotkey does not work:** another app may use it. Change it in Settings (privacy and stop shortcuts can be changed).
- **myDot will not start after an update:** wait two minutes (it rolls back by itself) or run `Rollback-MyDot.cmd`. An update whose AI model is unavailable is rolled back automatically and the reason is shown on the next start.
- **"No GitHub account is chosen for Copilot":** open Settings > Copilot sign-in account and enter the GitHub user name that has Copilot (underscores are allowed).
- **Reinstall or repair:** run `Install-MyDot.ps1` again; your `data` folder is not touched.
