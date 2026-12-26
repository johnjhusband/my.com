using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace MyDot;

// Always-on listening: window banner, privacy hotkey, settings, consent notice and the supervisor tool bridge.
internal sealed partial class MainForm
{
    private ListeningController listening = null!;
    private readonly MeetingMonitor meeting = new();
    private readonly HotKey privacyHotkey = new(0x4D46);
    private readonly Panel listenBanner = new() { Dock = DockStyle.Top, Height = 50 };
    private readonly Label listenLabel = new() { Dock = DockStyle.Fill, AutoSize = false, Font = new Font("Segoe UI", 15, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(14, 0, 0, 0), AccessibleName = "Listening state" };
    private readonly Label listenDetail = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, AccessibleName = "Listening detail" };
    private readonly Button privacyButton = new() { Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, Margin = new Padding(4, 7, 4, 7), AccessibleName = "Toggle privacy mode" };
    private readonly Button listenSettingsButton = new() { Text = "Listening settings...", Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat, Margin = new Padding(4, 7, 10, 7), AccessibleName = "Listening settings" };
    private readonly Dictionary<string, Icon> badgeIcons = new();
    private readonly System.Windows.Forms.Timer flash = new() { Interval = 130 };
    private int flashTicks;
    private bool privacyHotkeyOk, consentOpen;

    // Default Windows capture device id, or null if none is available.
    private static string? DefaultCaptureId()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
            return device.ID;
        }
        catch { return null; }
    }

    // Builds the listening controller, wires wake/dictation callbacks, the residency timer (30 s) and the privacy hotkey.
    private void CreateListening()
    {
        listening = new ListeningController(new ListeningOptions
        {
            Directory = Path.Combine(root, "data", "listening"),
            SettingsPath = Path.Combine(root, "data", "listening-settings.json"),
            StatusPath = Path.Combine(root, "data", "listening-status.json"),
            OpenEndpoint = () => new MicrophoneEndpoint(),
            DefaultDeviceId = DefaultCaptureId,
            Transcriber = new LocalSpeechTranscriber(speech),
            Meeting = meeting,
            AppSpeaking = () => voice.Speaking,
            Dictating = () => recorder.IsOpen || transitioning || transcribing || exiting,
            OnWake = text => OnUi(() => { _ = SendWakeRequestAsync(text); }),
            WakeVote = samples => CurrentWakeVoter()?.Vote(samples) ?? false
        });
        listening.StateChanged += () => OnUi(() => { UpdateListeningUi(); ManageWhisper(); });
        residencyTimer.Interval = 30_000;
        residencyTimer.Tick += (_, _) => ManageWhisper();
        residencyTimer.Start();
        privacyHotkey.Pressed += () => OnUi(TogglePrivacyUi);
        flash.Tick += (_, _) =>
        {
            flashTicks--;
            if (flashTicks <= 0) { flash.Stop(); flashTicks = 0; UpdateListeningUi(); return; }
            listenBanner.BackColor = flashTicks % 2 == 0 ? Color.White : Color.FromArgb(255, 214, 0);
            listenLabel.BackColor = listenBanner.BackColor; listenLabel.ForeColor = Color.Black;
        };
    }

    private WakeVoter? wakeVoter;
    private bool wakeVoterTried;
    private readonly object wakeVoterGate = new();

    // Created on first use after the setting is switched on; disposed when it is switched off. Failure just leaves the text matcher alone.
    private WakeVoter? CurrentWakeVoter()
    {
        var enabled = listening?.Settings.KeywordSpotter == true;
        lock (wakeVoterGate)
        {
            if (!enabled) { wakeVoter?.Dispose(); wakeVoter = null; wakeVoterTried = false; return null; }
            if (wakeVoter == null && !wakeVoterTried)
            {
                wakeVoterTried = true;
                wakeVoter = WakeVoterFactory.TryCreate(root, listening!.Settings, out var status);
                telemetry?.Event("wake-vote-init", ("status", status));
            }
            return wakeVoter;
        }
    }
    private readonly System.Windows.Forms.Timer residencyTimer = new();

    private DateTimeOffset? whisperUnneededSince;
    private int whisperOp;
    private bool DictationBusy => recorder.IsOpen || transitioning || transcribing || preparingSpeech || exiting;

    // Releases Foundry Whisper after the idle period outside Listening/Dictating, and brings it back when listening needs it
    // and it is not loaded. Dictation reloads it itself (see LoadWhisperInBackground), so no recording is ever refused.
    private void ManageWhisper()
    {
        if (listening == null || exiting || IsDisposed) return;
        var state = listening.Info.State;
        var settings = listening.Settings;
        var now = DateTimeOffset.UtcNow;
        if (WhisperResidency.Wanted(state)) whisperUnneededSince = null;
        else whisperUnneededSince ??= now;
        if (Volatile.Read(ref whisperOp) != 0) return;
        if (WhisperResidency.ShouldUnload(state, speech.Ready, DictationBusy, settings.WhisperIdleMinutes, whisperUnneededSince, new DateTimeOffset(speech.LastUsedUtc), now))
        {
            _ = UnloadWhisperAsync(state, settings.WhisperIdleMinutes);
            return;
        }
        if (WhisperResidency.ShouldReload(state, speech.Ready, speech.CanReload))
            LoadWhisperInBackground("listening");
    }

    private async Task UnloadWhisperAsync(ListenState state, int idleMinutes)
    {
        if (Interlocked.Exchange(ref whisperOp, 1) != 0) return;
        try
        {
            var before = Process.GetCurrentProcess().PrivateMemorySize64;
            if (!await speech.UnloadForIdleAsync()) return;
            GC.Collect();
            var freed = (before - Process.GetCurrentProcess().PrivateMemorySize64) / 1048576.0;
            telemetry?.Event("model-unload", ("model", "whisper"), ("privateDeltaMB", Math.Round(-freed, 1)), ("state", state.ToString()), ("idleMinutes", idleMinutes));
            OnUi(() => { speechStatus.Text = SpeechStatusText(); UpdateSpeechControls(); });
        }
        catch (Exception error) { telemetry?.Event("model-unload", ("model", "whisper"), ("ok", false), ("error", error.GetType().Name)); }
        finally { Volatile.Write(ref whisperOp, 0); }
    }

    // Starts loading Whisper in the background (idle unload, deferred single-engine start). Callers keep working meanwhile.
    private void LoadWhisperInBackground(string reason)
    {
        if (speech.Ready || !speech.CanReload || exiting) return;
        if (Interlocked.Exchange(ref whisperOp, 1) != 0) return;
        var before = Process.GetCurrentProcess().PrivateMemorySize64;
        var clock = Stopwatch.StartNew();
        OnUi(() => speechStatus.Text = "Loading the speech model (audio is kept meanwhile)...");
        _ = Task.Run(async () =>
        {
            var ok = false;
            try
            {
                await speech.EnsureLoadedAsync(text => OnUi(() => speechStatus.Text = text), lifetime.Token);
                ok = true;
            }
            catch (Exception) { /* transcription retries the load and reports the error */ }
            finally
            {
                telemetry?.Event("model-load", ("model", "whisper"), ("ok", ok), ("reason", reason), ("seconds", Math.Round(clock.Elapsed.TotalSeconds, 1)),
                    ("privateDeltaMB", Math.Round((Process.GetCurrentProcess().PrivateMemorySize64 - before) / 1048576.0, 1)));
                Volatile.Write(ref whisperOp, 0);
                OnUi(() => { speechStatus.Text = SpeechStatusText(); UpdateSpeechControls(); });
            }
        });
    }

    // Short status line for the speech model (loaded, unloaded-but-reloadable, or unavailable).
    private string SpeechStatusText()
    {
        if (speech.Ready) return $"{speech.ActiveProfile?.Label}. Dictation mic closed.";
        if (speech.CanReload) return $"{SpeechProfiles.Load(root).Label}: not in memory (frees RAM); loads when needed. Dictation mic closed.";
        return "Speech unavailable";
    }

    // Builds the top banner: state label, detail text, privacy toggle and listening settings button.
    private Control BuildListenBanner()
    {
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        table.ColumnStyles.Add(new(SizeType.Absolute, 300)); table.ColumnStyles.Add(new(SizeType.Percent, 100));
        table.ColumnStyles.Add(new(SizeType.Absolute, 250)); table.ColumnStyles.Add(new(SizeType.Absolute, 270));
        table.RowStyles.Add(new(SizeType.Percent, 100));
        table.Controls.Add(listenLabel, 0, 0); table.Controls.Add(listenDetail, 1, 0);
        table.Controls.Add(privacyButton, 2, 0); table.Controls.Add(listenSettingsButton, 3, 0);
        privacyButton.Click += (_, _) => TogglePrivacyUi();
        listenSettingsButton.Click += (_, _) => { if (ConsentPromptNeeded(listening.Settings)) ShowConsentIfNeeded(); else ShowListeningSettings(); };
        listenBanner.Controls.Add(table);
        return listenBanner;
    }

    private string PrivacyShortcut { get { var s = listening.Settings; return StopSpeaking.Describe(s.PrivacyModifiers, (Keys)s.PrivacyKey); } }

    // Banner text, colours and tray-icon badge for a listening state (high-contrast aware).
    private static (string Text, Color Back, Color Fore, string Badge) StyleFor(ListenState state)
    {
        if (SystemInformation.HighContrast)
        {
            var text = state switch { ListenState.Listening => "● LISTENING", ListenState.Private => "■ PRIVATE", ListenState.InMeeting => "◆ IN MEETING (private)", ListenState.Paused or ListenState.Dictating => "‖ PAUSED", ListenState.NoMic => "▲ NO MIC", _ => "○ LISTENING OFF" };
            return (text, SystemColors.Highlight, SystemColors.HighlightText, "dot");
        }
        // Distinguished by shape, text and brightness (blue / near-black / amber / purple / grey), never by red versus green.
        return state switch
        {
            ListenState.Listening => ("● LISTENING", Color.FromArgb(27, 85, 151), Color.White, "dot"),
            ListenState.Private => ("■ PRIVATE", Color.FromArgb(40, 40, 40), Color.White, "square"),
            ListenState.InMeeting => ("◆ IN MEETING (private)", Color.FromArgb(78, 38, 120), Color.White, "diamond"),
            ListenState.Paused or ListenState.Dictating => ("‖ PAUSED", Color.FromArgb(255, 200, 72), Color.Black, "bars"),
            ListenState.NoMic => ("▲ NO MIC - not listening", Color.FromArgb(255, 200, 72), Color.Black, "bars"),
            _ => ("○ LISTENING OFF", Color.FromArgb(222, 222, 222), Color.Black, "ring")
        };
    }

    // Refreshes banner, buttons, window title, tray text (max 63 chars) and badge icon from the current listening state.
    private void UpdateListeningUi()
    {
        if (listening == null || IsDisposed) return;
        var info = listening.Info;
        var style = StyleFor(info.State);
        var label = ListeningController.Label(info.State);
        var requestOpen = info.State == ListenState.Listening && listening.RequestOpen;
        listenLabel.Text = requestOpen ? "● LISTENING - listening for the rest..." : info.State == ListenState.Listening && listening.FollowUpActive ? "● LISTENING - conversation" : style.Text;
        listenDetail.Text = info.State switch
        {
            ListenState.Listening => $"Microphone OPEN, transcribed locally, logged encrypted. Say \"{Edition.Current.AssistantName} ...\". Private: {PrivacyShortcut}." + (speech.Ready ? "" : " Speech model still loading."),
            ListenState.Private => $"Microphone CLOSED ({info.Detail}). Nothing is captured. Resume: {PrivacyShortcut}.",
            _ => info.Detail.Length > 0 ? $"Microphone CLOSED: {info.Detail}." : "Microphone CLOSED."
        };
        if (info.State != ListenState.Listening && !listenDetail.Text.Contains("CLOSED")) listenDetail.Text += " Microphone CLOSED.";
        var privacyOn = listening.Settings.Privacy;
        privacyButton.Text = privacyOn ? $"Resume listening ({PrivacyShortcut})" : $"Go private ({PrivacyShortcut})";
        privacyButton.BackColor = Color.White; privacyButton.ForeColor = Color.Black;
        listenSettingsButton.Text = ConsentPromptNeeded(listening.Settings) ? "Read notice and start listening" : "Listening settings...";
        listenSettingsButton.AccessibleName = ConsentPromptNeeded(listening.Settings) ? "Read recording notice and start listening" : "Listening settings";
        listenSettingsButton.BackColor = Color.White; listenSettingsButton.ForeColor = Color.Black;
        if (flashTicks == 0)
        {
            listenBanner.BackColor = style.Back; listenLabel.BackColor = style.Back; listenDetail.BackColor = style.Back;
            listenLabel.ForeColor = style.Fore; listenDetail.ForeColor = style.Fore;
        }
        else listenDetail.BackColor = Color.Transparent;
        var title = $"myDot - {label}";
        if (Text != title) Text = title;
        var tip = privacyHotkeyOk ? title : title + " (privacy key unavailable)";
        tray.Text = tip.Length > 63 ? tip[..63] : tip;
        if (!badgeIcons.TryGetValue(style.Badge, out var icon)) badgeIcons[style.Badge] = icon = AppTheme.CreateIcon(style.Badge);
        if (!ReferenceEquals(tray.Icon, icon)) { tray.Icon = icon; Icon = icon; }
    }

    private void TogglePrivacyUi()
    {
        if (exiting) return;
        listening.TogglePrivacy();
        // A visual-only cue (no sound): the banner flashes briefly while the new state is applied.
        flashTicks = 6; flash.Start();
        UpdateListeningUi();
    }

    // Registers the global privacy hotkey from settings; on failure tells the user and keeps the banner button as the fallback.
    private void RegisterPrivacyHotkey()
    {
        var s = listening.Settings;
        var name = StopSpeaking.Describe(s.PrivacyModifiers, (Keys)s.PrivacyKey);
        try { privacyHotkey.Register(s.PrivacyModifiers, (uint)s.PrivacyKey); privacyHotkeyOk = true; }
        catch (Exception e)
        {
            privacyHotkeyOk = false;
            var text = $"The global privacy shortcut {name} could not be registered ({e.Message}) The banner's privacy button still works. Choose another in Listening settings.";
            Append("Privacy shortcut", text);
            ShowWindow();
            MessageBox.Show(this, text, "myDot privacy shortcut");
        }
        UpdateListeningUi();
    }

    // Dialog that captures a new privacy shortcut; restores the previous registration if the new one is rejected.
    private void ChangePrivacyHotkey(Form owner)
    {
        using var dialog = new Form { Text = "myDot privacy shortcut", Width = 480, Height = 160, StartPosition = FormStartPosition.CenterParent };
        var field = new TextBox { Dock = DockStyle.Top, ReadOnly = true, Text = $"Current: {PrivacyShortcut}. Press a new shortcut using Ctrl or Alt..." };
        dialog.Controls.Add(field);
        field.KeyDown += (_, e) =>
        {
            e.SuppressKeyPress = true;
            var next = (uint)((e.Alt ? 1 : 0) | (e.Control ? 2 : 0) | (e.Shift ? 4 : 0));
            if (!StopSpeaking.IsValidShortcut(next, e.KeyCode)) return;
            var previous = listening.Settings;
            var (oldModifiers, oldKey) = (previous.PrivacyModifiers, previous.PrivacyKey);
            try
            {
                privacyHotkey.Register(next, (uint)e.KeyCode);
                listening.Configure(x => { x.PrivacyModifiers = next; x.PrivacyKey = (int)e.KeyCode; });
                privacyHotkeyOk = true;
                UpdateListeningUi();
                dialog.Close();
            }
            catch (Exception error)
            {
                field.Text = error.Message;
                try { privacyHotkey.Register(oldModifiers, (uint)oldKey); } catch (Exception) { privacyHotkeyOk = false; UpdateListeningUi(); }
            }
        };
        PaintControls(dialog);
        dialog.ShowDialog(owner);
    }

    private const string ConsentText =
        "myDot can listen continuously through this laptop's microphone. Listening is ON by default; privacy is the hotkey.\n\n" +
        "• Speech is transcribed locally on this PC (no cloud service). Each transcript line is saved, encrypted for your Windows account, in a daily log for 365 days. Audio is deleted right after transcription.\n" +
        "• Only speech that STARTS with \"Cortana\" (spoken \"Court Anna\") or \"myDot\" becomes a request. Everything else is only logged, as data, and is never obeyed.\n" +
        "• It hears your voice AND anyone else speaking near the microphone. It does not capture system or call audio, but speakers in a call can be heard by the microphone.\n" +
        "• Recording other people can require their consent under law (some places need everyone's consent) and under your workplace's policy. You are responsible for using this lawfully. In meetings myDot stays private unless the meeting itself is being recorded (you can change this in Listening settings).\n" +
        "• Press Ctrl+Alt+P at any time to go PRIVATE: the microphone is closed, not just muted. It also goes private when the PC locks or sleeps.";

    // Shows the one-time notice. Listening never starts until it is acknowledged.
    internal static bool ConsentPromptNeeded(ListeningSettings s) => s.Enabled && s.ConsentAcknowledgedUtc == null;

    // Always a visible modal dialog (also when started at sign-in): the window is restored first so it cannot hide in the tray.
    private bool ShowConsentIfNeeded()
    {
        if (listening.Settings.ConsentAcknowledgedUtc != null || exiting) return true;
        if (!listening.Settings.Enabled) return false;
        if (consentOpen) return false;
        consentOpen = true;
        try
        {
            if (!Visible || WindowState == FormWindowState.Minimized) ShowWindow();
            using var dialog = new Form { Text = "myDot listening - recording notice", Width = 640, Height = 520, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true };
            var body = new Label { Text = Edition.ConsentWording(ConsentText), Dock = DockStyle.Fill, Padding = new Padding(14), AutoSize = false };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 56, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
            var accept = new Button { Text = "I understand - start listening", AutoSize = true, DialogResult = DialogResult.OK, Tag = "primary" };
            var decline = new Button { Text = "Not now (listening stays off)", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(accept); buttons.Controls.Add(decline);
            dialog.Controls.Add(body); dialog.Controls.Add(buttons);
            dialog.CancelButton = decline;
            PaintControls(dialog);
            if (dialog.ShowDialog(IsHandleCreated && Visible ? this : null) == DialogResult.OK) { listening.AcknowledgeConsent(); return true; }
            listening.SetEnabled(false);
            Append("Listening", "Listening mode is OFF because the recording notice was not accepted. Turn it on in Listening settings.");
            return false;
        }
        finally { consentOpen = false; UpdateListeningUi(); }
    }

    // Delivers a wake-word request to the runtime, or queues it if the runtime is not ready; also stops any speech output.
    private async Task SendWakeRequestAsync(string text)
    {
        if (exiting) return;
        voice.Stop();
        try
        {
            if (await PrivacyGateAsync(text, "this spoken request", "dictation") is not { } cleaned)
            {
                OnUi(() => request.Text = ComposerSettings.AppendDictation(request.Text, text));
                Append(Edition.Current.AssistantName, "I heard a request but held it; the text is in the request box.");
                return;
            }
            var outcome = await WakeDelivery.SubmitAsync(history, ready, message => runtime.SendAsync(message), cleaned);
            if (outcome == WakeDeliveryOutcome.QueuedNotReady) Append(Edition.Current.AssistantName, $"I heard a request, but {Edition.Current.EngineLabel} is not ready. It is queued and will be sent when {Edition.Current.EngineLabel} is ready.");
        }
        catch (Exception e) { Append("Runtime", e.Message); }
    }

    // Modal dialog for the listening options (enable, resume, meeting policy, privacy shortcut and more).
    private void ShowListeningSettings()
    {
        using var dialog = new Form { Text = "myDot listening settings", Width = 700, Height = 700, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(14) };
        var wide = new Size(640, 0);
        var s = listening.Settings;
        var enabled = new CheckBox { Text = "Listening mode: capture the microphone, transcribe locally and keep an encrypted log (default ON)", Checked = s.Enabled, AutoSize = true, MaximumSize = wide };
        var resume = new CheckBox { Text = "Resume listening after unlock or wake (default ON). When off, you stay PRIVATE until you resume.", Checked = s.ResumeAfterUnlock, AutoSize = true, MaximumSize = wide };
        var policy = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 460, AccessibleName = "In meetings policy" };
        policy.Items.AddRange(new object[] { "Follow the meeting's recording state (default)", "Always private in meetings", "Always listen in meetings" });
        policy.SelectedIndex = (int)s.MeetingPolicy;
        var keep = new CheckBox { Text = "Keep audio for mic diagnosis (default OFF). Segments are saved UNENCRYPTED under data\\listening\\debug and deleted after 24 hours.", Checked = s.KeepAudio, AutoSize = true, MaximumSize = wide };
        var shortcut = new Label { AutoSize = true, MaximumSize = wide, Text = $"Privacy hotkey: {PrivacyShortcut} (works when myDot is minimized)" };
        var change = new Button { Text = "Change privacy shortcut...", AutoSize = true };
        var retention = new Label { AutoSize = true, MaximumSize = wide, Text = $"Retention: {ListeningSettings.RetentionDays} days (fixed). Older encrypted logs are deleted at startup and daily. Audio is never kept beyond transcription unless diagnosis is on." };
        var deleteToday = new Button { Text = "Delete today's log", AutoSize = true };
        var deleteAll = new Button { Text = "Delete all listening logs", AutoSize = true };
        var scope = new Label { AutoSize = true, MaximumSize = wide, Text = "Records your voice and anyone near the microphone (not system audio). Others' voices in the room are captured too. Mind consent laws and workplace policy." };
        var status = new Label { AutoSize = true, MaximumSize = wide, Font = new Font("Consolas", 9), Text = listening.StatusLine() };
        var notice = new Button { Text = "Read the recording notice...", AutoSize = true };
        notice.Click += (_, _) =>
        {
            if (ConsentPromptNeeded(listening.Settings)) ShowConsentIfNeeded();
            else MessageBox.Show(dialog, Edition.ConsentWording(ConsentText), "myDot listening - recording notice");
        };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        var refresh = new System.Windows.Forms.Timer { Interval = 1000 };
        refresh.Tick += (_, _) => status.Text = listening.StatusLine();
        var suppress = false;
        enabled.CheckedChanged += (_, _) =>
        {
            if (suppress) return;
            if (enabled.Checked && listening.Settings.ConsentAcknowledgedUtc == null)
            {
                listening.SetEnabled(true);
                if (!ShowConsentIfNeeded()) { suppress = true; enabled.Checked = false; suppress = false; }
                return;
            }
            listening.SetEnabled(enabled.Checked);
        };
        resume.CheckedChanged += (_, _) => listening.Configure(x => x.ResumeAfterUnlock = resume.Checked);
        policy.SelectedIndexChanged += (_, _) => listening.Configure(x => x.MeetingPolicy = (MeetingPolicyMode)policy.SelectedIndex);
        keep.CheckedChanged += (_, _) => listening.Configure(x => x.KeepAudio = keep.Checked);
        change.Click += (_, _) => { ChangePrivacyHotkey(dialog); shortcut.Text = $"Privacy hotkey: {PrivacyShortcut} (works when myDot is minimized)"; };
        deleteToday.Click += (_, _) =>
        {
            if (MessageBox.Show(dialog, "Delete today's encrypted listening log? This cannot be undone.", "Delete today's log", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            var result = listening.Delete("today");
            Append("Listening", result.Removed > 0 ? "Today's listening log was deleted." : "There was no listening log for today.");
        };
        deleteAll.Click += (_, _) =>
        {
            if (MessageBox.Show(dialog, "Delete ALL encrypted listening logs (and any diagnostic audio)? This cannot be undone.", "Delete all listening logs", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            var result = listening.Delete("all");
            Append("Listening", $"Deleted {result.Removed} listening log file(s) and any diagnostic audio.");
        };
        var followLabel = new Label { Text = "Follow-up window (seconds; 0 disables):", AutoSize = true, Margin = new Padding(3, 10, 3, 0) };
        var follow = new NumericUpDown { Minimum = 0, Maximum = 600, Value = Math.Clamp(s.FollowUpSeconds, 0, 600), Width = 90, AccessibleName = "Follow-up window in seconds" };
        follow.ValueChanged += (_, _) => listening.Configure(x => x.FollowUpSeconds = (int)follow.Value);
        var endLabel = new Label { Text = "Request end pause (seconds; 0 submits at once):", AutoSize = true, Margin = new Padding(3, 10, 3, 0) };
        var endPause = new NumericUpDown { Minimum = 0, Maximum = 30, DecimalPlaces = 1, Increment = 0.5M, Value = (decimal)Math.Clamp(s.RequestEndSeconds, 0, 30), Width = 90, AccessibleName = "Request end pause in seconds" };
        endPause.ValueChanged += (_, _) => listening.Configure(x => x.RequestEndSeconds = (double)endPause.Value);
        var whisperIdleLabel = new Label { Text = "Unload Whisper after idle (minutes; 0 = never; applies while Private/Off/Paused):", AutoSize = true, MaximumSize = wide, Margin = new Padding(3, 10, 3, 0) };
        var whisperIdle = new NumericUpDown { Minimum = 0, Maximum = 240, Value = WhisperResidency.NormalizeMinutes(s.WhisperIdleMinutes), Width = 90, AccessibleName = "Whisper idle unload in minutes" };
        whisperIdle.ValueChanged += (_, _) => listening.Configure(x => x.WhisperIdleMinutes = (int)whisperIdle.Value);
        var keywordSpotter = new CheckBox { Text = "Experimental: keyword spotter + Silero VAD vote to arm the wake word (default OFF; needs models under data\\speech\\kws).", Checked = s.KeywordSpotter, AutoSize = true, MaximumSize = wide };
        keywordSpotter.CheckedChanged += (_, _) => listening.Configure(x => x.KeywordSpotter = keywordSpotter.Checked);
        var attribution = new Label { AutoSize = true, MaximumSize = wide, Text = "About speech recognition: speech is transcribed locally by Whisper (Foundry Local). The optional keyword spotter uses sherpa-onnx (Apache-2.0) and models you place under data\\speech\\kws." };
        foreach (var control in new Control[] { enabled, notice, resume, whisperIdleLabel, whisperIdle, keywordSpotter, followLabel, follow, endLabel, endPause, new Label { Text = "In meetings:", AutoSize = true, Margin = new Padding(3, 10, 3, 0) }, policy, shortcut, change, retention, keep, deleteToday, deleteAll, scope, attribution, status, close })
            flow.Controls.Add(control);
        dialog.Controls.Add(flow);
        dialog.AcceptButton = close;
        PaintControls(dialog);
        refresh.Start();
        try { dialog.ShowDialog(this); }
        finally { refresh.Stop(); refresh.Dispose(); UpdateListeningUi(); }
    }

    // Supervisor tools. Transcript text only ever leaves here as data inside a read result.
    // Handles supervisor listening tool requests (status, read, pause, resume, delete) and replies via SendVoiceResponseAsync.
    private void HandleListeningRequest(JsonElement message)
    {
        var id = message.GetProperty("id").GetString()!;
        var action = message.GetProperty("action").GetString();
        var args = message.TryGetProperty("args", out var a) ? a : default;
        string? Str(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        double? Num(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        try
        {
            switch (action)
            {
                case "status":
                    _ = SendVoiceResponseAsync(id, new { ok = true, status = listening.StatusObject() }, null);
                    break;
                case "read":
                {
                    var date = Str("date") ?? "today";
                    var day = date == "yesterday" ? DateOnly.FromDateTime(DateTime.Now.AddDays(-1)) : date == "today" ? DateOnly.FromDateTime(DateTime.Now) : DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    TimeOnly? start = TimeOnly.TryParse(Str("start"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var s0) ? s0 : null;
                    TimeOnly? end = TimeOnly.TryParse(Str("end"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var e0) ? e0 : null;
                    var query = Str("query");
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var r = listening.Read(day, start, end, query);
                            if (await PrivacyGateAsync(r.Text, "the listening transcript", "listening") is not { } text)
                                return (object)new { ok = false, error = new { code = "held", message = "The user held the transcript because the private-information filter could not check it." } };
                            return (object)new { ok = true, date = day.ToString("yyyy-MM-dd"), entries = r.Entries, matchedEntries = r.MatchedEntries, truncated = r.Truncated, corruptRecords = r.Corrupt, text };
                        }
                        catch (Exception e) { return (object)new { ok = false, error = new { code = "read-failed", message = e.Message } }; }
                    }).ContinueWith(t => SendVoiceResponseAsync(id, t.Result, null));
                    break;
                }
                case "pause":
                {
                    var minutes = Num("minutes") is { } m0 && double.IsFinite(m0) && m0 > 0 ? Math.Min(m0, 720) : (double?)null;
                    listening.Pause(minutes);
                    Append("Listening", minutes is > 0 ? $"The supervisor paused listening for {Math.Min(minutes.Value, 720):0.#} minutes." : "The supervisor paused listening until resumed.");
                    _ = SendVoiceResponseAsync(id, new { ok = true, state = listening.Info.State.ToString(), label = ListeningController.Label(listening.Info.State) }, null);
                    break;
                }
                case "resume":
                {
                    listening.Resume();
                    var info = listening.Info;
                    Append("Listening", "The supervisor ended the listening pause.");
                    _ = SendVoiceResponseAsync(id, new { ok = true, state = info.State.ToString(), label = ListeningController.Label(info.State), note = info.State == ListenState.Listening || info.State == ListenState.NoMic ? "Listening." : $"Pause ended, but listening stays {ListeningController.Label(info.State)}: {info.Detail}. Only the user can change that." }, null);
                    break;
                }
                case "delete":
                {
                    var scope = Str("scope");
                    if (scope is not ("today" or "all")) throw new ArgumentException("scope must be today or all.");
                    var result = listening.Delete(scope);
                    Append("Listening", scope == "all" ? $"The supervisor deleted all listening logs ({result.Removed} file(s)) at your request." : "The supervisor deleted today's listening log at your request.");
                    _ = SendVoiceResponseAsync(id, new { ok = true, scope, removed = result.Removed }, null);
                    break;
                }
                default: throw new ArgumentException("Unknown listening action.");
            }
        }
        catch (Exception e) when (e is ArgumentException or FormatException or IOException) { _ = SendVoiceResponseAsync(id, null, e.Message); }
    }
}
