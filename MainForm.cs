using Microsoft.Win32;
using System.Diagnostics;
using System.Text.Json;

namespace MyDot;

// Main window: conversation, dictation, task list, settings dialogs, tray, runtime bridge messages and shutdown.
// Related functionality lives in the MainForm.Listening, .Control and .Screen partial files.
/// <summary>The application's main window. It owns the runtime bridge, local speech, conversation history, tray icon and hotkeys; UI state is touched only on the UI thread (use <c>OnUi</c> from other threads).</summary>
internal sealed partial class MainForm : Form
{
    private readonly string root;
    private readonly RuntimeBridge runtime;
    private readonly ConversationStore history;
    private readonly LocalSpeech speech;
    private readonly AudioRecorder recorder = new();
    private readonly HotKey hotkey = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly NotifyIcon tray;
    private readonly Icon appIcon = AppTheme.CreateIcon();
    private readonly Label microphone = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "DICTATION MIC CLOSED", Font = new Font("Segoe UI", 11, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label runtimeStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = $"{Edition.Current.EngineLabel}: starting...", Tag = "muted" };
    private readonly Label speechStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "Speech: preparing local model...", Tag = "muted" };
    private readonly Label gainStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Text = "Windows input level: 100% on each listen. Monitoring is off.", Tag = "muted", TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label heroSubtitle = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Tag = "hero" };
    private string HeroText() => Edition.Current.IsDefault ? $"Your Microsoft AI supervisor. Say Cortana or myDot; Ctrl+Alt+P goes private.  |  {WorkerSettings.Label(WorkerSettings.AllowAll(root))}" : $"Your AI supervisor on your own {Edition.Current.EngineLabel} sign-in. Say {Edition.Current.AssistantName}; Ctrl+Alt+P goes private.  |  {WorkerSettings.Label(WorkerSettings.AllowAll(root))}";
    private readonly Label shortcutHint = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Tag = "muted", TextAlign = ContentAlignment.MiddleRight };
    private readonly ProgressBar signal = new() { Width = 96, Height = 14, AccessibleName = "Microphone signal strength", Style = ProgressBarStyle.Continuous };
    private readonly Label signalStatus = new() { Width = 175, Text = "Signal: microphone closed", Tag = "muted", TextAlign = ContentAlignment.MiddleLeft };
    private readonly Button toggle = new() { Text = "Start dictating", Width = 182, Height = 38, Tag = "primary" };
    private readonly Button send = new() { Text = "Send request", Dock = DockStyle.Fill, Enabled = false, Tag = "primary" };
    private readonly Button paste = new() { Text = "Paste (Ctrl+V)", Dock = DockStyle.Fill, AccessibleName = "Paste clipboard contents, including images and files" };
    private readonly FlowLayoutPanel chips = new() { Dock = DockStyle.Fill, AutoScroll = true, WrapContents = false, FlowDirection = FlowDirection.LeftToRight, AccessibleName = "Pasted attachments" };
    private readonly List<PasteItem> staged = new();
    private readonly Button discard = new() { Text = "Discard recording", Width = 156, Height = 38, Enabled = false };
    private readonly CheckBox voiceOn = new() { Text = "Voice on", AutoSize = true, Margin = new Padding(18, 9, 6, 3), AccessibleName = "Speak supervisor replies aloud" };
    private readonly Button stopSpeaking = new() { Text = "STOP TALKING", Dock = DockStyle.Fill, Visible = false, Margin = new Padding(0, 8, 10, 8), Font = new Font("Segoe UI", 12, FontStyle.Bold), AccessibleName = "Stop talking now. Shortcut Escape or the global stop shortcut" };
    private readonly HotKey stopHotkey = new(0x4D45);
    private readonly DateTimeOffset launchedAt = DateTimeOffset.Now.AddSeconds(-2);
    private readonly VoiceController voice;
    private readonly ComboBox speechOptions = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 365, DropDownWidth = 450, AccessibleName = "Local speech recognition model" };
    private readonly TextBox request = new() { Multiline = true, Dock = DockStyle.Fill, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Request or speech transcript" };
    private readonly RichTextBox conversation = new() { ReadOnly = true, Dock = DockStyle.Fill, DetectUrls = true, AccessibleName = "Supervisor conversation", Font = new Font("Segoe UI", 11f) };
    private readonly Button toggleDetails = new() { Text = "Show all", AutoSize = true, MinimumSize = new Size(0, 32), AccessibleName = "Toggle between hiding details and showing all conversation" };
    private readonly Button latestAnswer = new() { Text = "\u25B6 Latest answer", AutoSize = true, MinimumSize = new Size(0, 32), AccessibleName = "Jump to the latest supervisor answer" };
    private readonly Label detailsMode = new() { Text = "Mode: Hide details (noise collapsed)", AutoSize = true, Margin = new Padding(10, 8, 3, 3), Tag = "muted" };
    private readonly Label updateStatus = new() { Text = "", AutoSize = true, Margin = new Padding(10, 8, 3, 3), Tag = "muted", AccessibleName = "Software update status" };
    private readonly HashSet<string> expandedEntries = new();
    private readonly List<(int Start, int End, string Id)> toggleRanges = new();
    private bool hideDetails = true, positioned;
    private int latestStart = -1;
    private string? lastLatestId;
    private readonly ListView tasks = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, MultiSelect = false, HideSelection = false, AccessibleName = "Workers" };
    private readonly TextBox detail = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, AccessibleName = "Selected worker evidence" };
    private readonly TextBox feed = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, AccessibleName = "Selected worker live activity" };
    private readonly Dictionary<string, List<string>> feeds = new();
    private readonly Dictionary<string, DateTime> lastActivity = new();
    private readonly FlowLayoutPanel approvals = new() { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, AccessibleName = "Worker approvals" };
    private readonly Dictionary<string, JsonElement> taskData = new();
    private readonly CheckBox hideFinished = new() { Text = "Hide finished and cancelled", AutoSize = true, Margin = new Padding(12, 8, 3, 3), AccessibleName = "Hide finished and cancelled workers" };
    private readonly Dictionary<string, Control> decisionControls = new();
    private readonly TabPage workersPage = new("Workers (0)") { Padding = new Padding(12) };
    private readonly TabPage approvalsPage = new("Approvals (0)") { Padding = new Padding(12) };
    private readonly System.Windows.Forms.Timer recordingLimit = new() { Interval = 600000 };
    private readonly System.Windows.Forms.Timer gainMonitor = new() { Interval = 150 };
    private readonly System.Windows.Forms.Timer health = new() { Interval = 3000 };
    private bool greeted, ready, transitioning, transcribing, exiting, shutdownComplete, preparingSpeech, shownOnce, healthyReported, modelGateOpen;
    private string modelCheckCode = "pending";
    private long? lastRecognitionMilliseconds;
    private CancellationTokenSource? utterance;
    private uint modifiers = 3, key = (uint)Keys.Space;
    private string shortcut = "Ctrl+Alt+Space";
    private FormWindowState restoreWindowState = FormWindowState.Normal;
    private bool openRequested;
    private int activationCount;
    private bool supervisorBusy, installingUpdate;
    private CopilotAuthSettings.Status? copilotAuth;
    private Telemetry? telemetry;
    // Numbers and state names only: never conversation text or transcripts.
    private Dictionary<string, object?> TelemetryGauges()
    {
        var gauges = new Dictionary<string, object?>
        {
            ["conversationEntries"] = history.Entries.Count, ["conversationChars"] = history.TotalChars,
            ["pendingRequests"] = history.Composer.Pending.Count, ["listeningState"] = listening.Info.State.ToString(),
            ["listeningQueueDepth"] = listening.QueueDepth, ["speechReady"] = speech.Ready, ["speechProfile"] = speech.ActiveProfile?.Id,
            ["supervisorBusy"] = supervisorBusy, ["runtimeReady"] = ready, ["workers"] = taskData.Count, ["microphoneOpen"] = recorder.IsOpen,
            ["renderedItemLimit"] = visibleItems
        };
        if (runtime.ProcessId is int pid)
        {
            try { using var node = Process.GetProcessById(pid); gauges["runtimeWorkingSetMB"] = Math.Round(node.WorkingSet64 / 1048576.0, 1); } catch { }
            try
            {
                var m = ProcessTree.DescendantMemory(pid, "copilot-runtime");
                gauges["copilotRuntimeMB"] = m.WorkingSetMb; gauges["copilotRuntimePrivateMB"] = m.PrivateMb; gauges["copilotRuntimeCount"] = m.Count;
            }
            catch { }
        }
        var states = taskData.Values.Select(t => t.GetProperty("state").GetString()).ToList();
        gauges["warmWorkers"] = states.Count(s => s == "idle-warm");
        gauges["liveWorkers"] = states.Count(s => s is "idle-warm" or "starting" or "running" or "awaiting-approval");
        gauges["whisperLoaded"] = speech.Ready;
        return gauges;
    }
    private string? waitingUpdate;
    private DateTime lastSeenUpdate;

    public MainForm(string root, bool startInTray = false, bool startAtSignIn = false)
    {
        SuspendLayout();
        this.root = root;
        history = new ConversationStore(root);
        runtime = new RuntimeBridge(root);
        speech = new LocalSpeech(root);
        piiFilter = new PrivacyFilter(root);
        piiDetector = new PrivacyRegionDetector(piiFilter);
        voice = new VoiceController(root, () => recorder.IsOpen || transitioning || transcribing || exiting, text => OnUi(() => Append("Voice", text)));
        voice.StateChanged += () => OnUi(UpdateStopButton);
        stopHotkey.Pressed += () => voice.Stop();
        CreateListening();
        Text = "myDot - voice supervisor";
        Width = 1120; Height = 850;
        MinimumSize = new Size(850, 620);
        AutoSize = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        Icon = appIcon;
        Tag = "page";
        BuildLayout();
        telemetry = new Telemetry(Path.Combine(root, "data", "telemetry"), action => { try { BeginInvoke(action); return true; } catch (InvalidOperationException) { return false; } });
        telemetry.AttachUiThread();
        Telemetry.Current = telemetry;
        telemetry.Gauges = TelemetryGauges;
        InitPrivacy();
        RenderHistory();
        request.Text = history.Composer.Draft;
        request.TextChanged += (_, _) => history.SaveDraft(request.Text);
        speechOptions.Items.AddRange(SpeechProfiles.All.Cast<object>().ToArray());
        speechOptions.SelectedItem = SpeechProfiles.Load(root);
        speechOptions.SelectedIndexChanged += async (_, _) => await PrepareSpeechAsync();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open myDot", null, (_, _) => ShowWindow());
        menu.Items.Add("Toggle microphone", null, async (_, _) => await ToggleAsync());
        menu.Items.Add("Exit (pauses unfinished work)", null, (_, _) => Exit());
        tray = new NotifyIcon { Text = "myDot - microphone CLOSED", Icon = appIcon, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => ShowWindow();
        runtime.Message += value => OnUi(() => Receive(value));
        runtime.Failed += text => OnUi(() =>
        {
            if (exiting) return;
            ready = false; send.Enabled = false;
            runtimeStatus.Text = $"{Edition.Current.EngineLabel}: stopped - use Restart runtime";
            Append("Runtime", text);
        });
        hotkey.Pressed += async () => await ToggleAsync();
        InitControl();
        recorder.UnexpectedStop += error => OnUi(async () =>
        {
            await StopRecordingAsync(false);
            Append("Microphone", error?.Message ?? "Recording stopped unexpectedly and was discarded.");
        });
        toggle.Click += async (_, _) => await ToggleAsync();
        discard.Click += async (_, _) => await StopRecordingAsync(false);
        send.Click += async (_, _) => await SubmitAsync();
        voiceOn.Checked = voice.Settings.Enabled;
        voiceOn.CheckedChanged += (_, _) =>
        {
            try { voice.Apply(Clone(voice.Settings, enabled: voiceOn.Checked)); }
            catch (Exception e) { Append("Voice", e.Message); }
        };
        stopSpeaking.Click += (_, _) => voice.Stop();
        // Typing must never interrupt speech; only speaking, the stop control, Esc or the stop hotkey do.
        request.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true; e.Handled = true;
                if (!e.Control && ComposerSettings.ForEnter(e.Alt, e.Shift) == EnterAction.Newline) request.SelectedText = Environment.NewLine;
                else await SubmitAsync();
            }
            else if (e.Control && e.KeyCode == Keys.V && !ClipboardInbox.IsPlainTextPaste()) { e.SuppressKeyPress = true; e.Handled = true; PasteClipboard(); }
        };
        paste.Click += (_, _) => { PasteClipboard(); request.Focus(); };
        tasks.ShowItemToolTips = true;
        tasks.SelectedIndexChanged += (_, _) => { RefreshDetail(); RefreshFeed(); };
        recordingLimit.Tick += async (_, _) => await StopRecordingAsync(true);
        gainMonitor.Tick += async (_, _) =>
        {
            try
            {
                recorder.MaintainInputLevel();
                signal.Value = Math.Clamp((int)(recorder.SignalLevel * 100), 0, 100);
                signalStatus.Text = signal.Value >= 97 ? "Signal: possible clipping" : $"Signal: {signal.Value}%";
                gainStatus.Text = $"{recorder.DeviceName} | Windows input 100% | {recorder.GainCorrections} level corrections";
            }
            catch (Exception error)
            {
                await StopRecordingAsync(false);
                gainStatus.Text = "Input-level control failed. Microphone closed; recording discarded.";
                gainStatus.ForeColor = AppTheme.OnAttention;
                Append("Microphone level", error.Message);
                ShowWindow();
            }
        };
        health.Tick += (_, _) =>
        {
            using var tick = Telemetry.Op("health-timer");
            SaveHealth();
            var manifest = Path.Combine(root, "data", "updates", "pending.json");
            if (File.Exists(manifest) && File.GetLastWriteTimeUtc(manifest) != lastSeenUpdate)
            {
                lastSeenUpdate = File.GetLastWriteTimeUtc(manifest);
                waitingUpdate = manifest;
            }
            if (waitingUpdate != null) _ = InstallUpdateAsync(waitingUpdate);
        };
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPower;
        Shown += async (_, _) =>
        {
            if (startInTray && !openRequested) Hide();
            if (startAtSignIn && !openRequested) WindowState = FormWindowState.Minimized;
            LoadHotkey();
            RegisterPrivacyHotkey();
            ShowConsentIfNeeded();
            try
            {
                if (StartupRegistration.Preferred(root) && !StartupRegistration.Registered(root))
                    StartupRegistration.Apply(root, true);
            }
            catch (Exception e) { Append("Windows sign-in", $"Automatic opening could not be configured: {e.Message}"); }
            health.Start();
            telemetry?.Start();
            shownOnce = true;
            SaveHealth();
            try { runtime.Start(); } catch (Exception e) { Append("Runtime", e.Message); }
            await PrepareSpeechAsync(startup: true);
        };
        FormClosing += OnClosing;
        Resize += (_, _) =>
        {
            if (WindowState != FormWindowState.Minimized) restoreWindowState = WindowState;
        };
        ResizeEnd += (_, _) => WindowPreferences.Save(root, this, restoreWindowState);
        PaintControls(this);
        StyleStopButton();
        UpdateStopButton();
        UpdateListeningUi();
        ResumeLayout(performLayout: true);
        WindowPreferences.Apply(this, root);
    }

    // Builds the tabbed window layout (conversation, request box, workers, settings controls).
    private void BuildLayout()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(16), Tag = "page" };
        layout.RowStyles.Add(new(SizeType.Absolute, 90));
        layout.RowStyles.Add(new(SizeType.Absolute, 158));
        layout.RowStyles.Add(new(SizeType.Absolute, 206));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.Absolute, 52));
        var hero = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Padding = new Padding(16, 5, 16, 5), Tag = "hero", Margin = new Padding(0, 0, 0, 12) };
        hero.ColumnStyles.Add(new(SizeType.Percent, 100)); hero.ColumnStyles.Add(new(SizeType.Absolute, 270)); hero.ColumnStyles.Add(new(SizeType.Absolute, 112));
        hero.RowStyles.Add(new(SizeType.Absolute, 44)); hero.RowStyles.Add(new(SizeType.Percent, 100));
        hero.Controls.Add(new Label { Text = "myDot", Font = new Font("Segoe UI", 22, FontStyle.Bold), Dock = DockStyle.Fill, Tag = "hero", Margin = Padding.Empty }, 0, 0);
        heroSubtitle.Text = HeroText();
        hero.Controls.Add(heroSubtitle, 0, 1);
        hero.Controls.Add(stopSpeaking, 1, 0); hero.SetRowSpan(stopSpeaking, 2);
        var settings = new Button { Text = "Settings", Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 8) };
        var settingsMenu = new ContextMenuStrip();
        settingsMenu.Items.Add("Change listening shortcut...", null, (_, _) => ChangeHotkey());
        settingsMenu.Items.Add("Change stop-speaking shortcut...", null, (_, _) => ChangeStopHotkey());
        settingsMenu.Items.Add($"Restart {Edition.Current.EngineLabel} runtime", null, async (_, _) => await RestartRuntimeAsync());
        if (Edition.Current.Engine == "copilot") settingsMenu.Items.Add("Copilot sign-in account (pinned)...", null, async (_, _) => await ChangePinnedLoginAsync());
        settingsMenu.Items.Add("Worker limits (idle minutes, warm, live)...", null, (_, _) => ShowWorkerLimits());
        settingsMenu.Items.Add("Retry speech setup", null, async (_, _) => await PrepareSpeechAsync());
        settingsMenu.Items.Add("Voice settings (voice, speed, volume, test)...", null, (_, _) => ShowVoiceSettings());
        settingsMenu.Items.Add("Computer control (off by default)...", null, (_, _) => ShowControlSettings());
        AddPrivacyMenuItem(settingsMenu);
        settingsMenu.Items.Add(new ToolStripSeparator());
        var startup = new ToolStripMenuItem("Open myDot at Windows sign-in") { Checked = StartupRegistration.Preferred(root) };
        startup.Click += (_, _) =>
        {
            try { StartupRegistration.Apply(root, !startup.Checked); startup.Checked = !startup.Checked; }
            catch (Exception e) { Append("Windows sign-in", e.Message); }
        };
        settingsMenu.Items.Add(startup);
        var autoSend = new ToolStripMenuItem("Send automatically when mic turns off") { Checked = ComposerSettings.AutoSendOnMicOff(root) };
        autoSend.Click += (_, _) =>
        {
            try
            {
                ComposerSettings.SetAutoSendOnMicOff(root, !autoSend.Checked); autoSend.Checked = !autoSend.Checked;
                if (recorder.IsOpen)
                {
                    toggle.Text = ComposerSettings.StopLabel(autoSend.Checked);
                    microphone.Text = ComposerSettings.DictatingLabel(autoSend.Checked);
                }
            }
            catch (Exception e) { Append("Settings", e.Message); }
        };
        settingsMenu.Items.Add(autoSend);
        var allowAll = new ToolStripMenuItem("Supervisor and workers: allow all (auto-approve, no prompts)") { Checked = WorkerSettings.AllowAll(root) };
        allowAll.Click += (_, _) =>
        {
            try
            {
                WorkerSettings.SetAllowAll(root, !allowAll.Checked);
                allowAll.Checked = !allowAll.Checked;
                heroSubtitle.Text = HeroText();
            }
            catch (Exception e) { Append("Worker approvals", e.Message); }
        };
        settingsMenu.Items.Add(allowAll);
        settingsMenu.Items.Add("Open telemetry folder (hang and memory diagnostics)", null, (_, _) =>
        {
            var folder = Path.Combine(root, "data", "telemetry");
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        });
        settingsMenu.Items.Add("Open historical source prompt", null, (_, _) =>
            Process.Start(new ProcessStartInfo(Path.Combine(root, "SOURCE-PROMPT.md")) { UseShellExecute = true }));
        settingsMenu.Items.Add("Install validated pending update", null, async (_, _) =>
            await InstallUpdateAsync(Path.Combine(root, "data", "updates", "pending.json")));
        settingsMenu.Items.Add("Roll back to previous version...", null, async (_, _) => await RollBackAsync());
        settingsMenu.Items.Add($"myDot {Application.ProductVersion.Split('+')[0]} - conversation and work resume automatically").Enabled = false;
        settingsMenu.Items.Add("Exit and pause unfinished work", null, (_, _) => Exit());
        settings.Click += (_, _) => settingsMenu.Show(settings, new Point(0, settings.Height));
        settings.Disposed += (_, _) => settingsMenu.Dispose();
        hero.Controls.Add(settings, 2, 0); hero.SetRowSpan(settings, 2);
        layout.Controls.Add(hero, 0, 0);

        var voice = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12, 4, 12, 6), Margin = new Padding(0, 0, 0, 12) };
        voice.RowStyles.Add(new(SizeType.Absolute, 30));
        voice.RowStyles.Add(new(SizeType.Absolute, 46));
        voice.RowStyles.Add(new(SizeType.Absolute, 34));
        voice.RowStyles.Add(new(SizeType.Percent, 100));
        var voiceHeading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        voiceHeading.ColumnStyles.Add(new(SizeType.Percent, 100)); voiceHeading.ColumnStyles.Add(new(SizeType.Absolute, 108)); voiceHeading.ColumnStyles.Add(new(SizeType.Absolute, 190));
        voiceHeading.Controls.Add(microphone, 0, 0); voiceHeading.Controls.Add(signal, 1, 0); voiceHeading.Controls.Add(signalStatus, 2, 0);
        voice.Controls.Add(voiceHeading, 0, 0);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        actions.Controls.Add(toggle); actions.Controls.Add(discard);
        actions.Controls.Add(voiceOn);
        voice.Controls.Add(actions, 0, 1);
        var speechActions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        speechActions.ColumnStyles.Add(new(SizeType.Absolute, 112)); speechActions.ColumnStyles.Add(new(SizeType.Absolute, 380)); speechActions.ColumnStyles.Add(new(SizeType.Percent, 100));
        speechActions.RowStyles.Add(new(SizeType.Percent, 100));
        speechActions.Controls.Add(new Label { Text = "Speech model:", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        speechActions.Controls.Add(speechOptions, 1, 0);
        speechActions.Controls.Add(shortcutHint, 2, 0);
        voice.Controls.Add(speechActions, 0, 2); voice.Controls.Add(gainStatus, 0, 3);
        layout.Controls.Add(voice, 0, 1);

        var compose = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(12, 6, 12, 12), Margin = new Padding(0, 0, 0, 12) };
        compose.ColumnStyles.Add(new(SizeType.Percent, 100)); compose.ColumnStyles.Add(new(SizeType.Absolute, 146));
        compose.RowStyles.Add(new(SizeType.Absolute, 32)); compose.RowStyles.Add(new(SizeType.Percent, 100)); compose.RowStyles.Add(new(SizeType.Absolute, 76));
        compose.Controls.Add(new Label { Text = "Your request (Enter sends; Alt+Enter or Shift+Enter new line; Ctrl+V pastes text, images, files)", Font = new Font(Font, FontStyle.Bold), Dock = DockStyle.Fill }, 0, 0);
        compose.Controls.Add(paste, 1, 0);
        compose.Controls.Add(request, 0, 1); compose.Controls.Add(send, 1, 1);
        compose.Controls.Add(chips, 0, 2); compose.SetColumnSpan(chips, 2);
        layout.Controls.Add(compose, 0, 2);

        var tabs = new TabControl { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Point(18, 7) };
        var conversationPage = new TabPage("Conversation") { Padding = new Padding(14) };
        conversationPage.Controls.Add(conversation);
        var conversationBar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(0, 0, 0, 6) };
        toggleDetails.Click += (_, _) => SetHideDetails(!hideDetails);
        latestAnswer.Click += (_, _) => RenderHistory(jumpToLatest: true);
        conversationBar.Controls.Add(latestAnswer); conversationBar.Controls.Add(toggleDetails); conversationBar.Controls.Add(detailsMode); conversationBar.Controls.Add(updateStatus);
        conversationPage.Controls.Add(conversationBar);
        conversation.MouseClick += (_, e) => ConversationClicked(e);
        tabs.TabPages.Add(conversationPage); tabs.TabPages.Add(workersPage); tabs.TabPages.Add(BuildModelsPage()); tabs.TabPages.Add(approvalsPage);
        var split = new SplitContainer { Dock = DockStyle.Fill, Size = new Size(1060, 270), SplitterDistance = 620, Panel1MinSize = 200, Panel2MinSize = 200 };
        tasks.Columns.Add("Name / Purpose", 400); tasks.Columns.Add("State", 95); tasks.Columns.Add("ID", 65);
        tasks.Resize += (_, _) => FitNameColumn();
        var workers = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1 };
        workers.RowStyles.Add(new(SizeType.Percent, 100)); workers.RowStyles.Add(new(SizeType.Absolute, 78));
        workers.Controls.Add(tasks, 0, 0);
        var workerActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true };
        AddButton(workerActions, "Cancel worker", async (_, _) => await SelectedCommand("cancel"));
        AddButton(workerActions, "Resume / follow-up", async (_, _) => await SelectedCommand("resume", request.Text));
        AddButton(workerActions, "Open folder", (_, _) => OpenFolder(false));
        AddButton(workerActions, "VS Code", (_, _) => OpenFolder(true));
        AddButton(workerActions, "Clear finished and cancelled", async (_, _) => await ClearFinishedAsync());
        hideFinished.CheckedChanged += (_, _) => RebuildTaskList();
        workerActions.Controls.Add(hideFinished);
        workers.Controls.Add(workerActions, 0, 1);
        split.Panel1.Controls.Add(workers);
        var evidence = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        evidence.RowStyles.Add(new(SizeType.Percent, 50)); evidence.RowStyles.Add(new(SizeType.Absolute, 24)); evidence.RowStyles.Add(new(SizeType.Percent, 50));
        evidence.Controls.Add(detail, 0, 0);
        evidence.Controls.Add(new Label { Text = "Live activity (newest last)", Font = new Font(Font, FontStyle.Bold), Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomLeft }, 0, 1);
        evidence.Controls.Add(feed, 0, 2);
        split.Panel2.Controls.Add(evidence);
        workersPage.Controls.Add(split);
        approvalsPage.Controls.Add(approvals);
        layout.Controls.Add(tabs, 0, 3);
        var status = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(2, 8, 0, 0), Tag = "page" };
        status.RowStyles.Add(new(SizeType.Percent, 34)); status.RowStyles.Add(new(SizeType.Percent, 33)); status.RowStyles.Add(new(SizeType.Percent, 33));
        status.Controls.Add(runtimeStatus, 0, 0); status.Controls.Add(speechStatus, 0, 1); status.Controls.Add(privacyStatus, 0, 2);
        layout.Controls.Add(status, 0, 4);
        Controls.Add(layout);
        Controls.Add(BuildListenBanner());
        conversation.LinkClicked += (_, e) =>
        {
            if (Uri.TryCreate(e.LinkText, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        };
        AnnounceUpdatedVersion();
        if (history.Entries.Count == 0)
        {
            Append("myDot", Edition.Current.IsDefault
                ? "Say Cortana (or myDot) followed by a request: always-on listening is ON by default and the banner above always shows LISTENING or PRIVATE (Ctrl+Alt+P toggles privacy). To dictate instead, click Start dictating, speak, then click Stop and submit (with auto-send off it reads Stop and add to message).\n\nmyDot supervises separate GitHub Copilot workers. Closing minimizes to the taskbar; opening myDot again reveals this window. Conversation, drafts and unfinished work recover after restart. Settings > Exit pauses work."
                : $"Say {Edition.Current.AssistantName} followed by a request. This edition starts PRIVATE (microphone closed); Ctrl+Alt+P toggles privacy and the banner above always shows LISTENING or PRIVATE. To dictate instead, click Start dictating, speak, then click Stop and submit.\n\nmyDot supervises separate {Edition.Current.EngineLabel} workers on your own sign-in. Closing minimizes to the taskbar; opening myDot again reveals this window. Conversation, drafts and unfinished work recover after restart. Settings > Exit pauses work.");
            Append("Compare speech models", "Choose a model and wait for ready, then click Start dictating, speak and click Stop and submit.\n\nWindows input level is set to 100% on each listen and checked every 150 ms while listening. Monitoring stops with capture; this is not a microphone-driver repair.");
        }
    }

    private static void AddButton(Control parent, string text, EventHandler handler)
    {
        var button = new Button { Text = text, AutoSize = true, MinimumSize = new Size(0, 32) };
        button.Click += handler;
        parent.Controls.Add(button);
    }
    private static void PaintControls(Control control)
    {
        AppTheme.Apply(control);
    }
    // Runs the action on the UI thread (posted if called from another thread); ignored once the form is disposed.
    private void OnUi(Action action, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) { try { BeginInvoke(() => { using var _ = Telemetry.Op("ui:" + caller); action(); }); } catch (InvalidOperationException) { } }
        else { using var _ = Telemetry.Op("ui:" + caller); action(); }
    }
    // Adds a conversation entry and re-renders; returns false for blank text or a duplicate id.
    private bool Append(string who, string text, string? id = null, DateTimeOffset? timestamp = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        bool added;
        using (Telemetry.Op("conversation-store-add")) added = history.Add(who, text, id, timestamp);
        if (!added) return false;
        RenderHistory();
        return true;
    }
    private const int RenderPage = 150;
    private int visibleItems = RenderPage;
    private const string ShowEarlierId = "\u0000show-earlier";
    private Font? renderBold, renderBig;
    private List<ViewItem> renderedItems = new();
    private readonly List<int> renderedStarts = new();
    private int renderedFrom = -1, renderedVisible, renderedHidden;
    private bool renderedHide;
    // Text offset where an incremental render re-draws from. common == starts.Count when every rendered item is unchanged
    // (a repeat render or a pure append); indexing starts[common] then crashed startup in 0.15.4 and 0.15.6.
    internal static int IncrementalCut(IReadOnlyList<int> starts, int common, int textLength) =>
        common >= 0 && common < starts.Count ? Math.Min(starts[common], textLength) : textLength;
    // Rebuilds the Conversation tab from history (showing the latest RenderPage items, more on request), redrawing only from the first changed item.
    private void RenderHistory(bool jumpToLatest = false)
    {
        using var _ = Telemetry.Op("render-conversation");
        List<ViewItem> all;
        using (Telemetry.Op("render:build")) all = ConversationView.Build(history.Entries, hideDetails, expandedEntries, history.Composer.HeardIds.ToHashSet());
        // Only the newest items are drawn; rendering every entry made each new message cost O(history).
        // The window start stays put between renders so an append only touches the changed tail.
        var from = 0;
        var canReuse = renderedFrom >= 0 && renderedVisible == visibleItems && renderedHide == hideDetails &&
            renderedFrom <= all.Count && all.Count - renderedFrom <= visibleItems * 2 && !jumpToLatest;
        if (canReuse) from = renderedFrom;
        else if (all.Count > visibleItems)
        {
            from = all.Count - visibleItems;
            while (from < all.Count && all[from].Kind != ViewKind.TurnHeader) from++;
            if (from >= all.Count) from = all.Count - visibleItems;
        }
        var hidden = from;
        var items = all.GetRange(from, all.Count - from);
        var latest = items.FirstOrDefault(i => i.Latest);
        var keepTop = conversation.TextLength > 0 ? conversation.GetCharIndexFromPosition(new Point(2, 2)) : 0;
        var newReply = latest is not null && latest.EntryId != lastLatestId;
        // Longest unchanged prefix of what is already on screen.
        var common = 0;
        if (canReuse && renderedHidden == hidden && renderedItems.Count == renderedStarts.Count)
        {
            var max = Math.Min(items.Count, renderedItems.Count);
            while (common < max && items[common].Equals(renderedItems[common])) common++;
        }
        var incremental = canReuse && renderedHidden == hidden && common > 0;
        SendMessage(conversation.Handle, 0x000B, IntPtr.Zero, IntPtr.Zero); // WM_SETREDRAW off
        renderBold = new Font(conversation.Font, FontStyle.Bold);
        renderBig = new Font(conversation.Font.FontFamily, conversation.Font.Size + 1.5f, FontStyle.Bold);
        try
        {
            int firstNew;
            using (Telemetry.Op(incremental ? "render:cut-tail" : "render:clear"))
            {
                if (incremental)
                {
                    // common == renderedStarts.Count when nothing on screen changed (only items appended, or a repeat render).
                    var cut = IncrementalCut(renderedStarts, common, conversation.TextLength);
                    if (cut < conversation.TextLength)
                    {
                        conversation.Select(cut, conversation.TextLength - cut);
                        conversation.SelectedText = "";
                    }
                    toggleRanges.RemoveAll(r => r.Start >= cut);
                    if (latestStart >= cut) latestStart = -1;
                    renderedItems.RemoveRange(common, renderedItems.Count - common);
                    renderedStarts.RemoveRange(common, renderedStarts.Count - common);
                    firstNew = common;
                }
                else
                {
                    conversation.Clear();
                    toggleRanges.Clear();
                    renderedItems.Clear(); renderedStarts.Clear();
                    latestStart = -1;
                    if (hidden > 0)
                    {
                        var start = conversation.TextLength;
                        conversation.SelectionColor = AppTheme.Muted; conversation.SelectionFont = renderBold;
                        conversation.AppendText($"[+] {hidden:N0} earlier items are not shown (click to show {Math.Min(RenderPage, hidden):N0} more)\n");
                        toggleRanges.Add((start, conversation.TextLength, ShowEarlierId));
                    }
                    firstNew = 0;
                }
            }
            using (Telemetry.Op("render:items"))
                for (var i = firstNew; i < items.Count; i++)
                {
                    renderedStarts.Add(conversation.TextLength);
                    renderedItems.Add(items[i]);
                    RenderItem(items[i]);
                }
        }
        finally
        {
            renderBold.Dispose(); renderBig.Dispose(); renderBold = renderBig = null;
            SendMessage(conversation.Handle, 0x000B, (IntPtr)1, IntPtr.Zero);
            using (Telemetry.Op("render:invalidate")) conversation.Invalidate();
        }
        renderedFrom = from; renderedVisible = visibleItems; renderedHide = hideDetails; renderedHidden = hidden;
        lastLatestId = latest?.EntryId;
        using (Telemetry.Op("render:scroll"))
        {
            if ((jumpToLatest || newReply || !positioned) && latestStart >= 0)
            {
                positioned = true;
                ScrollConversationTo(latestStart);
            }
            else if (latestStart < 0 && !positioned) { positioned = true; ScrollConversationTo(conversation.TextLength); }
            else ScrollConversationTo(Math.Min(keepTop, conversation.TextLength));
        }
        latestAnswer.Enabled = latestStart >= 0;
    }    private void ScrollConversationTo(int index)
    {
        // Scroll to the end first so the target lands at the top of the view when scrolling back up.
        conversation.SelectionLength = 0;
        conversation.SelectionStart = conversation.TextLength;
        conversation.ScrollToCaret();
        conversation.SelectionStart = index;
        conversation.ScrollToCaret();
    }
    private void RenderItem(ViewItem item)
    {
        var local = item.Time.LocalDateTime;
        var time = local.Date == DateTime.Today ? local.ToString("t") : local.ToString("g");
        using var itemScope = Telemetry.Op("render-item");
        var bold = renderBold!; var big = renderBig!;
        void Write(string text, Color fore, Color back, Font font)
        {
            conversation.SelectionStart = conversation.TextLength;
            conversation.SelectionLength = 0;
            conversation.SelectionColor = fore;
            conversation.SelectionBackColor = back;
            conversation.SelectionFont = font;
            conversation.AppendText(text);
        }
        // Speakers differ by text label, left bar and tint (blue vs dark orange: safe for red-green colour blindness).
        var contrast = SystemInformation.HighContrast;
        var plain = conversation.BackColor;
        var isYou = item.Kind == ViewKind.TurnHeader && item.Heading == "You";
        var isCortana = item.Kind == ViewKind.Reply;
        var bar = contrast ? AppTheme.Accent : isYou ? Color.FromArgb(27, 85, 151) : isCortana ? Color.FromArgb(150, 72, 0) : AppTheme.Muted;
        var tint = contrast || !(isYou || isCortana) ? plain
            : isYou ? Color.FromArgb(228, 238, 250)
            : item.Latest ? Color.FromArgb(255, 222, 165) : Color.FromArgb(255, 241, 219);
        var barText = isYou ? "\u258C " : isCortana ? "\u2590 " : "  ";
        void Line(string prefix, IEnumerable<MdSpan> spans, bool code = false)
        {
            Write(barText, bar, tint, bold);
            if (prefix.Length > 0) Write(prefix, AppTheme.Ink, tint, conversation.Font);
            foreach (var span in spans)
            {
                var style = (span.Bold ? FontStyle.Bold : 0) | (span.Italic ? FontStyle.Italic : 0);
                using var font = span.Code ? new Font("Consolas", conversation.Font.Size, style) : style == 0 ? null : new Font(conversation.Font, style);
                var spanFont = font ?? conversation.Font;
                Write(span.Text, AppTheme.Ink, span.Code && !contrast ? Color.FromArgb(235, 235, 235) : tint, spanFont);
            }
            Write("\n", AppTheme.Ink, tint, conversation.Font);
        }
        if (item.Kind == ViewKind.TurnHeader)
        {
            Write("\n" + new string('\u2500', 48) + "\n", AppTheme.Muted, plain, conversation.Font);
            Write($"{barText}{item.Heading}  {time}\n", bar, tint, bold);
        }
        else if (isCortana && item.Final)
        {
            if (item.Latest) latestStart = conversation.TextLength;
            Write($"{barText}\u25B6 {(item.Latest ? $"LATEST ANSWER from {Edition.Current.AssistantName}" : $"{Edition.Current.AssistantName} - ANSWER")}  {time}\n", bar, tint, big);
        }
        else
            Write($"{barText}{item.Heading}  {time}\n", bar, tint, bold);
        if (item.Collapsed)
        {
            var start = conversation.TextLength;
            Line("[+] ", new[] { new MdSpan(item.Summary + "  (click to expand)") });
            toggleRanges.Add((start, conversation.TextLength, item.EntryId));
            return;
        }
        if (item.Collapsible)
        {
            var start = conversation.TextLength;
            Line("[-] ", new[] { new MdSpan("Click here to collapse") });
            toggleRanges.Add((start, conversation.TextLength, item.EntryId));
        }
        if (isCortana)
            foreach (var line in Markdown.Parse(item.Body)) Line(line.Prefix, line.Spans, line.Code);
        else
            foreach (var line in item.Body.TrimEnd().Replace("\r\n", "\n").Split('\n')) Line("", new[] { new MdSpan(line) });
    }    private void SetHideDetails(bool hide)
    {
        hideDetails = hide;
        toggleDetails.Text = hide ? "Show all" : "Hide details";
        detailsMode.Text = hide ? "Mode: Hide details (noise collapsed)" : "Mode: Show all";
        expandedEntries.Clear();
        RenderHistory();
    }
    // Toggles a collapsed entry (or loads earlier items) when its toggle text is clicked; ignored while text is selected.
    private void ConversationClicked(MouseEventArgs e)
    {
        if (conversation.SelectionLength > 0) return;
        var index = conversation.GetCharIndexFromPosition(e.Location);
        foreach (var (start, end, id) in toggleRanges)
            if (index >= start && index < end)
            {
                if (id == ShowEarlierId) visibleItems += RenderPage;
                else if (!expandedEntries.Remove(id)) expandedEntries.Add(id);
                RenderHistory();
                return;
            }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    /// <summary>Brings the window to the front from any thread (used by the single-instance activation).</summary>
    internal void Reveal() => OnUi(ShowWindow);
    private void ShowWindow()
    {
        openRequested = true;
        WindowPreferences.Reveal(this, restoreWindowState);
        activationCount++;
        SaveHealth();
    }

    // Starts or stops the dictation microphone (stopping submits or inserts the text per the auto-send setting).
    private async Task ToggleAsync()
    {
        if (exiting || transitioning || preparingSpeech) return;
        if (recorder.IsOpen) { await StopRecordingAsync(true); return; }
        if (transcribing) { Append("myDot", "Still transcribing the previous recording. Microphone is CLOSED."); return; }
        if (!speech.Ready && !speech.CanReload) { ShowWindow(); Append("myDot", "Local speech is not ready. You can type a request or retry speech setup."); return; }
        voice.Stop();
        transitioning = true;
        listening.Reconcile(false); // listening yields the microphone to dictation
        try
        {
            utterance?.Dispose();
            utterance = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            recorder.Start();
            BeginDictationEngineLoad();
            gainMonitor.Start();
            recordingLimit.Start();
            microphone.Text = ComposerSettings.DictatingLabel(ComposerSettings.AutoSendOnMicOff(root));
            microphone.BackColor = AppTheme.Attention;
            microphone.ForeColor = AppTheme.OnAttention;
            gainStatus.ForeColor = AppTheme.Muted;
            gainStatus.Text = $"{recorder.DeviceName} | Windows input level 100% - enforcement active";
            UpdateListeningUi();
            toggle.Text = ComposerSettings.StopLabel(ComposerSettings.AutoSendOnMicOff(root));
            discard.Enabled = true;
            tray.ShowBalloonTip(2000, "myDot is listening", $"Press {shortcut} again to {(ComposerSettings.AutoSendOnMicOff(root) ? "stop and submit" : "stop and add the text to the message")}.", ToolTipIcon.Info);
        }
        catch (Exception e)
        {
            gainMonitor.Stop();
            recordingLimit.Stop();
            recorder.Dispose();
            microphone.Text = "DICTATION MIC CLOSED";
            microphone.BackColor = Color.Transparent;
            microphone.ForeColor = AppTheme.Ink;
            toggle.Text = "Start dictating";
            discard.Enabled = false;
            UpdateListeningUi();
            gainStatus.Text = "Listening did not start. Microphone closed.";
            Append("Microphone", e.Message);
            ShowWindow();
        }
        finally { transitioning = false; UpdateSpeechControls(); SaveHealth(); }
    }

    // Closes the dictation microphone and transcribes the recording; submit=false cancels the utterance.
    private async Task StopRecordingAsync(bool submit)
    {
        if (!submit) utterance?.Cancel();
        if (!recorder.IsOpen || transitioning) return;
        transitioning = true;
        gainMonitor.Stop();
        recordingLimit.Stop();
        byte[] audio;
        try { audio = await recorder.StopAsync(); }
        catch (Exception e)
        {
            recorder.Dispose();
            Append("Microphone", e.Message);
            return;
        }
        finally
        {
            microphone.Text = "DICTATION MIC CLOSED";
            microphone.BackColor = Color.Transparent;
            microphone.ForeColor = AppTheme.Ink;
            gainStatus.Text = "Windows input level: 100% on each listen. Monitoring is off.";
            signal.Value = 0;
            signalStatus.Text = "Signal: microphone closed";
            UpdateListeningUi();
            toggle.Text = "Start dictating";
            discard.Enabled = submit && !exiting;
            transitioning = false;
            UpdateSpeechControls();
            SaveHealth();
        }
        if (!submit || exiting) { Array.Clear(audio); return; }
        transcribing = true;
        UpdateSpeechControls();
        var path = Path.Combine(root, "data", "recording.wav");
        try
        {
            if (recorder.IsOpen) throw new InvalidOperationException("Refusing transcription while microphone is open.");
            var token = utterance?.Token ?? lifetime.Token;
            await File.WriteAllBytesAsync(path, audio, token);
            Array.Clear(audio);
            speechStatus.Text = speech.Ready ? "Transcribing locally (dictation mic closed)..." : "Loading the speech model, then transcribing (dictation mic closed)...";
            var watch = Stopwatch.StartNew();
            var text = await Task.Run(() => TranscribeDictationAsync(path, token), token);
            watch.Stop();
            lastRecognitionMilliseconds = watch.ElapsedMilliseconds;
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) { ShowWindow(); Append("Speech", "No speech recognized. Nothing was sent."); return; }
            request.Text = ComposerSettings.AppendDictation(request.Text, text);
            request.SelectionStart = request.TextLength;
            ShowWindow();
            Append("Speech", $"{lastDictationEngine}: {watch.Elapsed.TotalSeconds:F2}s recognition (after capture).");
            if (ComposerSettings.AutoSendOnMicOff(root)) await SubmitAsync();
            else Append("myDot", "Dictation added to the request box. Press Enter to send.");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { ShowWindow(); Append("Speech", $"{e.Message} Nothing was sent."); }
        finally
        {
            Array.Clear(audio);
            if (File.Exists(path)) File.Delete(path);
            transcribing = false;
            discard.Enabled = false;
            speechStatus.Text = SpeechStatusText();
            UpdateSpeechControls();
            SaveHealth();
        }
    }

    private static object[] AttachmentPayload(IEnumerable<PasteItem>? items) =>
        (items ?? Enumerable.Empty<PasteItem>()).Select(i => (object)new { path = i.Path, kind = i.Kind, description = i.Description, reference = i.Reference }).ToArray();

    // Pastes clipboard content: text into the request box, other payloads as staged attachment chips (see ClipboardInbox).
    private void PasteClipboard()
    {
        var result = ClipboardInbox.Capture(root, staged);
        if (result.Text != null) request.SelectedText = result.Text;
        foreach (var item in result.Items) { staged.Add(item); AddChip(item); }
        foreach (var note in result.Notes) Append("Clipboard", note);
        if (result.Items.Count > 0)
            Append("Clipboard", string.Join("\n", result.Items.Select(i => $"{i.Name} ({ClipboardInbox.Format(i.Size)}): {ClipboardInbox.Describe(i)}")) +
                "\nSaved under data\\inbox; the supervisor and workers can read these paths.");
    }

    private void AddChip(PasteItem item)
    {
        var chip = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 0, 8, 0), Padding = new Padding(4) };
        if (item.Kind == "image")
        {
            try
            {
                using var source = Image.FromFile(item.Path);
                chip.Controls.Add(new PictureBox { Width = 56, Height = 56, SizeMode = PictureBoxSizeMode.Zoom, Image = new Bitmap(source, new Size(56, 56)), AccessibleName = $"Thumbnail of {item.Name}" });
            }
            catch (Exception) { /* thumbnail is optional */ }
        }
        var label = new Label { AutoSize = true, MaximumSize = new Size(260, 0), Text = $"{item.Name}\n{(item.Reference ? "folder" : ClipboardInbox.Format(item.Size))} - {ClipboardInbox.Describe(item)}", Margin = new Padding(4, 2, 4, 0) };
        var remove = new Button { Text = "Remove", AutoSize = true, AccessibleName = $"Remove attachment {item.Name}" };
        remove.Click += (_, _) =>
        {
            staged.Remove(item);
            chips.Controls.Remove(chip); chip.Dispose();
            if (!item.Reference) try { File.Delete(item.Path); } catch (IOException) { /* leave it in the inbox */ }
        };
        chip.Controls.Add(label); chip.Controls.Add(remove);
        chips.Controls.Add(chip);
    }

    // Queues the request box text and staged attachments durably, then sends them to the runtime; refuses while the runtime is not ready.
    private async Task SubmitAsync()
    {
        var text = request.Text.Trim();
        if (text.Length == 0 && staged.Count == 0) return;
        if (text.Length == 0) text = "(see pasted attachments)";
        if (!ready) { Append("myDot", $"{Edition.Current.EngineLabel} is not ready. The request remains in the input box."); return; }
        if (piiGateBusy) return;
        piiGateBusy = true;
        try
        {
            var attachments = staged.ToList();
            // Everything the engine will see is cleaned first; a held request stays in the input box.
            if (await PrivacyGateAsync(text, "this request", "typed", attachments) is not { } cleaned) return;
            text = cleaned;
            var pending = history.Queue(text, attachments);
            request.Clear();
            staged.Clear(); chips.Controls.Clear();
            await runtime.SendAsync(new { type = "submit", id = pending.Id, text, attachments = AttachmentPayload(attachments) });
        }
        catch (Exception e) { Append("Runtime", e.Message); }
        finally { piiGateBusy = false; }
    }

    private string lastDictationEngine = "";

    // Dictation starts recording at once; Whisper reloads in the background while the user talks if it was unloaded.
    private void BeginDictationEngineLoad() => LoadWhisperInBackground("dictation");

    private async Task<string> TranscribeDictationAsync(string path, CancellationToken token)
    {
        lastDictationEngine = speech.ActiveProfile?.Label ?? SpeechProfiles.Load(root).Label;
        return await speech.TranscribeAsync(path, token);
    }

    private async Task PrepareSpeechAsync(bool startup = false)
    {
        if (exiting || preparingSpeech || transcribing || recorder.IsOpen) return;
        if (speechOptions.SelectedItem is not SpeechProfile profile) return;
        if (speech.ActiveProfile?.Id == profile.Id) return;
        preparingSpeech = true;
        UpdateSpeechControls();
        var privateBefore = Process.GetCurrentProcess().PrivateMemorySize64;
        var loadClock = Stopwatch.StartNew();
        try
        {
            await Task.Run(() => speech.InitializeAsync(text => OnUi(() => speechStatus.Text = text), lifetime.Token, profile));
            telemetry?.Event("model-load", ("model", "whisper:" + profile.Id), ("ok", true), ("seconds", Math.Round(loadClock.Elapsed.TotalSeconds, 1)),
                ("privateDeltaMB", Math.Round((Process.GetCurrentProcess().PrivateMemorySize64 - privateBefore) / 1048576.0, 1)));
            SpeechProfiles.Save(root, profile);
            Append("Speech", $"{profile.Label} ready. Audio is transcribed on this laptop.");
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            speechStatus.Text = "Local speech unavailable - typed requests still work";
            Append("Speech setup", e.Message);
        }
        finally
        {
            preparingSpeech = false;
            UpdateSpeechControls();
            SaveHealth();
        }
    }

    // Enables or disables dictation controls according to whether the mic or speech engine is busy.
    private void UpdateSpeechControls()
    {
        var busy = exiting || preparingSpeech || transitioning || transcribing;
        speechOptions.Enabled = !busy && !recorder.IsOpen;
        toggle.Enabled = !busy && (recorder.IsOpen || speech.Ready || speech.CanReload);
        listening?.Reconcile(false);
    }

    // Dispatches a message from the runtime bridge by its type (ready, history, accepted, task updates, tool requests, updates...); runs on the UI thread.
    private void Receive(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            telemetry?.Event("bridge-bad-message", ("type", "(none)"));
            return;
        }
        var type = typeElement.GetString();
        try { ReceiveCore(message, type); }
        // A malformed message from the runtime is dropped; it must never reach the UI thread's unhandled-exception dialog.
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or InvalidCastException or ArgumentException or NullReferenceException or OverflowException)
        {
            telemetry?.Event("bridge-bad-message", ("type", type), ("error", e.GetType().Name));
        }
    }

    private void ReceiveCore(JsonElement message, string? type)
    {
        using var receiveScope = Telemetry.Op("bridge-message:" + type);
        switch (type)
        {
            case "ready":
                ready = true; send.Enabled = true; runtimeStatus.Text = $"{Edition.Current.EngineLabel}: ready";
                foreach (var task in message.GetProperty("tasks").EnumerateArray()) UpdateTask(task);
                foreach (var pending in history.Composer.Pending.ToArray()) _ = ResendAsync(pending);
                GreetOnce();
                RequestModelCheck();
                break;
            case "history":
                foreach (var entry in message.GetProperty("entries").EnumerateArray())
                    history.Add(entry.GetProperty("who").GetString()!, entry.GetProperty("text").GetString()!,
                        entry.GetProperty("id").GetString(), entry.GetProperty("timestamp").GetDateTimeOffset());
                RenderHistory();
                break;
            case "accepted":
                history.Acknowledge(message.GetProperty("id").GetString()!, message.GetProperty("text").GetString()!,
                    message.GetProperty("timestamp").GetDateTimeOffset());
                RenderHistory();
                break;
            case "status": runtimeStatus.Text = message.GetProperty("text").GetString(); break;
            case "slow-call": telemetry?.SlowCall($"host-app-call:{message.GetProperty("kind").GetString()}:{message.GetProperty("action").GetString()}", message.GetProperty("ms").GetDouble()); break;
            case "worker-lifecycle":
            {
                object? runtimeMb = null;
                try { if (runtime.ProcessId is int rpid) runtimeMb = ProcessTree.DescendantMemoryMb(rpid, "copilot-runtime"); } catch { }
                telemetry?.Event("worker-" + message.GetProperty("event").GetString(), ("task", message.GetProperty("id").GetString()), ("reason", message.GetProperty("reason").GetString()),
                    ("warm", message.GetProperty("warm").GetInt32()), ("live", message.GetProperty("live").GetInt32()), ("running", message.GetProperty("running").GetInt32()),
                    ("copilotRuntimeMB", runtimeMb));
                break;
            }
            case "auth":
                copilotAuth = CopilotAuthSettings.Parse(message);
                if (copilotAuth is { Ok: false } bad) Append($"{Edition.Current.EngineLabel} sign-in", bad.Message);
                break;
            case "model-check":
                OnModelCheck(message);
                break;
            case "tasks-removed":
                foreach (var removed in message.GetProperty("ids").EnumerateArray())
                {
                    var removedId = removed.GetString()!;
                    taskData.Remove(removedId); feeds.Remove(removedId); lastActivity.Remove(removedId);
                }
                RebuildTaskList();
                break;
            case "voice-request": HandleVoiceRequest(message); break;
            case "control-state": HandleControlState(message); break;
            case "control-activity": HandleControlActivity(message); break;
            case "control-request": HandleControlRequest(message); break;
            case "listening-request": HandleListeningRequest(message); break;
            case "screen-request": HandleScreenRequest(message); break;
            case "isolation": Append("Supervisor", "Verified: seventeen coordination tools only (dispatch, status, cancel, harnesses, delegated updates, message_worker, set_worker_title, read-only read_file/list_directory, the app's own voice controls list_voices/set_voice/speak_sample, listening_status/read/pause/resume/delete, and screen_windows/screen_look, which deliver locally redacted screenshots). No execution tools."); break;
            case "supervisor-state":
                var wasBusy = supervisorBusy;
                supervisorBusy = message.GetProperty("busy").GetBoolean();
                runtimeStatus.Text = supervisorBusy ? $"{Edition.Current.EngineLabel}: supervising..." : $"{Edition.Current.EngineLabel}: ready";
                if (wasBusy && !supervisorBusy) listening?.ReplyFinished();
                break;
            case "message":
                var replyText = message.GetProperty("text").GetString() ?? "";
                var added = Append("myDot", replyText, message.GetProperty("id").GetString(),
                    message.GetProperty("timestamp").GetDateTimeOffset());
                // Only new live replies are spoken: not the startup acknowledgement, restored history or duplicates.
                if (added && message.TryGetProperty("speak", out var speak) && speak.ValueKind == JsonValueKind.True &&
                    message.GetProperty("timestamp").GetDateTimeOffset() >= launchedAt)
                    voice.Enqueue(replyText);
                if (!Visible || WindowState == FormWindowState.Minimized) tray.ShowBalloonTip(3000, "myDot update", "Open myDot to read the supervisor's update.", ToolTipIcon.Info);
                break;
            case "task": UpdateTask(message.GetProperty("task")); break;
            case "update-status": ShowUpdateStatus(message.GetProperty("text").GetString() ?? ""); break;
            case "update-ready": _ = InstallUpdateAsync(message.GetProperty("manifest").GetString()!); break;
            case "worker-output":
                var id = message.GetProperty("id").GetString()!;
                if (SelectedId() == id) detail.AppendText("\r\n" + message.GetProperty("text").GetString());
                break;
            case "activity":
                AddActivity(message.GetProperty("id").GetString()!, message.GetProperty("entry"), true);
                break;
            case "activity-history":
                var historyId = message.GetProperty("id").GetString()!;
                feeds[historyId] = new();
                foreach (var entry in message.GetProperty("entries").EnumerateArray()) AddActivity(historyId, entry, false);
                if (SelectedId() == historyId) RefreshFeed();
                break;
            case "decision": AddDecision(message); break;
            case "decision-closed":
                var decisionId = message.GetProperty("id").GetString()!;
                if (decisionControls.Remove(decisionId, out var control)) { approvals.Controls.Remove(control); control.Dispose(); }
                approvalsPage.Text = $"Approvals ({decisionControls.Count})";
                break;
            case "error": Append("Error", message.GetProperty("text").GetString() ?? "Unknown error"); break;
            case "reply-checked":
                AddReplyCheck(message.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array
                    ? rules.EnumerateArray().Select(r => r.GetString() ?? "").Where(r => r.Length > 0).ToArray() : []);
                break;
            case "reply-check": Append("Reply check", message.GetProperty("text").GetString() ?? ""); break;
            case "fatal":
                ready = false; send.Enabled = false;
                runtimeStatus.Text = $"{Edition.Current.EngineLabel}: unavailable - restart runtime";
                Append("Runtime", message.GetProperty("text").GetString() ?? "");
                break;
        }
        SaveHealth();
    }

    private async Task ResendAsync(PendingRequest pending)
    {
        try { await runtime.SendAsync(new { type = "submit", id = pending.Id, text = pending.Text, attachments = AttachmentPayload(pending.Attachments) }); }
        catch (Exception e) { Append("Request recovery", e.Message); }
    }
    // Spoken once per real app start by the app's own voice; the timestamp only stops a relaunch loop from repeating it.
    private void GreetOnce()
    {
        if (greeted) return;
        greeted = true;
        var marker = Path.Combine(root, "data", "last-greeting.txt");
        try
        {
            DateTimeOffset? last = File.Exists(marker) && DateTimeOffset.TryParse(File.ReadAllText(marker), out var t) ? t : null;
            if (!VoiceGreeting.ShouldGreet(voice.Settings, last, DateTimeOffset.UtcNow)) return;
            File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("o"));
        }
        catch (IOException) { }
        Append("Startup greeting", VoiceGreeting.Text);
        voice.EnqueueGreeting();
    }
    // Update progress is a single small status label; only a failure or the post-relaunch "Updated to" reach the Conversation tab.
    private void ShowUpdateStatus(string text)
    {
        var line = System.Text.RegularExpressions.Regex.Replace(text.ReplaceLineEndings(" "), @"\s+", " ").Trim();
        updateStatus.Text = line.Length == 0 ? "" : "Update: " + (line.Length > 110 ? line[..110] + "..." : line);
        if (line.StartsWith("Release validation failed", StringComparison.Ordinal)) Append("Software update", line);
    }
    // Records a "Updated to vX" notice (or a pending rollback/safety notice) after a relaunch, tracking the last seen version in data.
    private void AnnounceUpdatedVersion()
    {
        var version = Application.ProductVersion.Split('+')[0];
        var marker = Path.Combine(root, "data", "last-version.txt");
        var notice = UpdateSafety.TakeNotice(root);
        if (notice != null) Append("Software update", notice);
        try
        {
            var previous = File.Exists(marker) ? File.ReadAllText(marker).Trim() : "";
            if (notice == null && previous.Length > 0 && previous != version) Append("Software update", $"Updated to v{version}");
            if (previous != version) File.WriteAllText(marker, version);
        }
        catch (IOException) { }
    }
    // After confirmation, restores the previous known-good version via UpdateSafety and exits so it can relaunch.
    private async Task RollBackAsync()
    {
        if (exiting || installingUpdate) return;
        var current = Application.ProductVersion.Split('+')[0];
        var previous = UpdateSafety.Previous(root, current);
        if (previous == null) { Append("Software update", "No earlier known-good version is saved yet; one is kept each time an update installs."); return; }
        var answer = MessageBox.Show(this,
            $"Restore myDot v{previous.Version} (saved {previous.SavedAt.ToLocalTime():g}) and block v{current} from automatic reinstall?\n\nmyDot will close and reopen. Conversation, listening logs and settings are kept.",
            "Roll back to previous version", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;
        installingUpdate = true;
        try
        {
            UpdateSafety.LaunchRollback(root, previous.Version);
            await Task.Yield();
            Exit();
        }
        catch (Exception e) { installingUpdate = false; Append("Software update", $"Rollback was not started: {e.Message}"); }
    }
    // Installs a staged update only when idle (no dictation, pending requests or active workers), then exits so it can relaunch; waits otherwise.
    private async Task InstallUpdateAsync(string manifest)
    {
        if (exiting || installingUpdate) return;
        var firstWait = waitingUpdate != manifest;
        waitingUpdate = manifest;
        if (recorder.IsOpen || transcribing || preparingSpeech || supervisorBusy || history.Composer.Pending.Count > 0)
        {
            if (firstWait) ShowUpdateStatus("Update ready; installs when listening, transcription and requests finish.");
            return;
        }
        if (taskData.Values.Any(t => t.GetProperty("state").GetString() is "queued" or "resume-queued" or "running" or "starting" or "awaiting-approval" or "cancelling"))
        {
            if (firstWait) ShowUpdateStatus("Update ready; installs when other workers finish.");
            return;
        }
        installingUpdate = true;
        try
        {
            var version = SoftwareUpdate.Validate(root, manifest);
            if (UpdateSafety.IsBlocked(root, version))
            {
                UpdateSafety.DiscardStaged(root, manifest);
                Append("Software update", $"v{version} was rolled back earlier and is blocked, so the staged copy was discarded. Stage a new version number to try again.");
                return;
            }
            ShowUpdateStatus($"Installing {version} and reopening...");
            SoftwareUpdate.Launch(root, manifest);
            await Task.Yield();
            Exit();
        }
        catch (Exception e) { Append("Software update", $"Update was not installed: {e.Message}"); }
        finally { installingUpdate = false; waitingUpdate = null; }
    }

    // Strips a leading "Title:" label and extra whitespace from a model-generated task title.
    private static string CleanTitle(string value)
    {
        var flat = System.Text.RegularExpressions.Regex.Replace(value.ReplaceLineEndings(" "), @"\s+", " ").Trim();
        flat = System.Text.RegularExpressions.Regex.Replace(flat, @"^[\s*_#>""'`]*title[\s*_]*(?::|\s[-–—]\s)[\s*_""'`]*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        return flat.Equals("title", StringComparison.OrdinalIgnoreCase) ? "" : flat;
    }
    private static bool IsFinishedState(string state) => state is "result-ready" or "failed" or "cancelled";
    private void FitNameColumn()
    {
        if (tasks.Columns.Count < 3) return;
        var scrollbar = SystemInformation.VerticalScrollBarWidth;
        // Name takes all remaining width; at least wide enough for a 45-character title.
        var floor = TextRenderer.MeasureText(new string('W', 38), tasks.Font).Width;
        tasks.Columns[0].Width = Math.Max(floor, tasks.ClientSize.Width - tasks.Columns[1].Width - tasks.Columns[2].Width - scrollbar - 4);
    }
    // Rebuilds the Workers list from the cached task data, keeping the selection where possible.
    private void RebuildTaskList()
    {
        var keep = SelectedId();
        tasks.BeginUpdate();
        tasks.Items.Clear();
        foreach (var task in taskData.Values.ToArray()) ApplyTaskRow(task);
        tasks.EndUpdate();
        if (keep != null && tasks.Items.ContainsKey(keep)) tasks.Items[keep]!.Selected = true;
        else if (tasks.Items.Count > 0) tasks.Items[0].Selected = true;
        else { detail.Text = ""; feed.Text = ""; }
        workersPage.Text = $"Workers ({tasks.Items.Count}{(tasks.Items.Count != taskData.Count ? $" of {taskData.Count}" : "")})";
    }
    private void ApplyTaskRow(JsonElement task)
    {
        var id = task.GetProperty("id").GetString()!;
        var state = task.GetProperty("state").GetString()!;
        var row = tasks.Items.Cast<ListViewItem>().FirstOrDefault(item => item.Name == id);
        if (hideFinished.Checked && IsFinishedState(state)) { if (row != null) tasks.Items.Remove(row); return; }
        if (row == null) { row = new ListViewItem { Name = id, Text = "" }; row.SubItems.Add(""); row.SubItems.Add(id[..Math.Min(8, id.Length)]); tasks.Items.Add(row); }
        var objective = task.GetProperty("objective").GetString()!;
        var title = task.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? CleanTitle(t.GetString() ?? "") : "";
        if (title.Length == 0) title = "(untitled - ask supervisor to name it)";
        row.Text = title;
        row.SubItems[1].Text = state;
        row.ToolTipText = $"{title}\r\n\r\n{(objective.Length > 500 ? objective[..500] + "…" : objective)}";
    }
    private async Task ClearFinishedAsync()
    {
        var count = taskData.Values.Count(t => IsFinishedState(t.GetProperty("state").GetString()!));
        if (count == 0) { Append("Workers", "There are no finished or cancelled workers to clear."); return; }
        var answer = MessageBox.Show(this, $"Remove {count} finished, failed or cancelled worker(s) from the list? Their folders and evidence on disk are kept.", "Clear workers", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
        if (answer != DialogResult.OK) return;
        try { await runtime.SendAsync(new { type = "clear-finished" }); }
        catch (Exception e) { Append("Runtime", e.Message); }
    }
    private void UpdateTask(JsonElement task)
    {
        if (task.ValueKind != JsonValueKind.Object) return;
        foreach (var required in new[] { "id", "state", "objective" })
            if (!task.TryGetProperty(required, out var field) || field.ValueKind != JsonValueKind.String) return;
        var id = task.GetProperty("id").GetString()!;
        taskData[id] = task.Clone();
        ApplyTaskRow(taskData[id]);
        workersPage.Text = $"Workers ({tasks.Items.Count}{(tasks.Items.Count != taskData.Count ? $" of {taskData.Count}" : "")})";
        if (tasks.SelectedItems.Count == 0 && tasks.Items.ContainsKey(id)) tasks.Items[id]!.Selected = true;
        if (SelectedId() == id) RefreshDetail();
    }
    private string? SelectedId() => tasks.SelectedItems.Count > 0 ? tasks.SelectedItems[0].Name : null;
    private void AddActivity(string id, JsonElement entry, bool live)
    {
        static string Field(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var stamp = DateTime.TryParse(Field(entry, "t"), null, System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when.ToLocalTime() : DateTime.Now;
        if (!feeds.TryGetValue(id, out var list)) feeds[id] = list = new();
        var line = $"{stamp:HH:mm:ss}  [{Field(entry, "kind")}] {Field(entry, "summary")}";
        list.Add(line);
        if (list.Count > 200) list.RemoveRange(0, list.Count - 200);
        lastActivity[id] = stamp;
        if (live && SelectedId() == id)
        {
            if (feed.TextLength > 60000) RefreshFeed();
            else feed.AppendText((feed.TextLength > 0 ? "\r\n" : "") + line);
        }
    }
    private void RefreshFeed()
    {
        var id = SelectedId();
        feed.Text = id != null && feeds.TryGetValue(id, out var list) ? string.Join("\r\n", list) : "";
        feed.SelectionStart = feed.TextLength; feed.ScrollToCaret();
    }
    private void RefreshDetail()
    {
        var id = SelectedId();
        if (id == null || !taskData.TryGetValue(id, out var task)) return;
        static string Read(JsonElement task, string name) => task.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        var idle = lastActivity.TryGetValue(id, out var seen) ? $"last activity {seen:HH:mm:ss} ({(int)(DateTime.Now - seen).TotalSeconds}s ago at refresh)" : "no activity recorded";
        detail.Text = $"{(CleanTitle(Read(task, "title")) is { Length: > 0 } shown ? shown : "(untitled)")}\r\nID: {id} (secondary)\r\nState: {Read(task, "state")}\r\nActivity: {idle}\r\nWorkspace: {Read(task, "workspace")}\r\n\r\n{Read(task, "objective")}\r\n\r\n{Read(task, "log")}\r\n{Read(task, "error")}\r\n\r\nRESULT / EVIDENCE\r\n{Read(task, "result")}";
    }
    private async Task SelectedCommand(string type, string text = "")
    {
        var id = SelectedId();
        if (id == null) return;
        try
        {
            if (text.Trim().Length > 0)
            {
                var cleaned = await PrivacyGateAsync(text, "this follow-up", "typed");
                if (cleaned == null) return;
                text = cleaned;
            }
            await runtime.SendAsync(new { type, id, text });
        }
        catch (Exception e) { Append("Runtime", e.Message); }
    }
    private void OpenFolder(bool editor)
    {
        var id = SelectedId();
        if (id == null) return;
        var folder = taskData[id].GetProperty("workspace").GetString()!;
        if (!Directory.Exists(folder)) { Append("Folder", "Worker folder no longer exists."); return; }
        try
        {
            if (editor)
            {
                var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "Code.exe");
                if (!File.Exists(executable)) throw new FileNotFoundException("VS Code was not found at its installed user location.");
                var info = new ProcessStartInfo(executable) { UseShellExecute = false };
                info.ArgumentList.Add(folder);
                Process.Start(info);
                Append("Handoff", "Opened the worker folder in VS Code. This does not start or control Copilot Chat.");
            }
            else Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception e) { Append("Handoff", e.Message); }
    }

    private void AddDecision(JsonElement message)
    {
        var id = message.GetProperty("id").GetString()!;
        var taskId = message.GetProperty("taskId").GetString()!;
        var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        panel.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(980, 0), Text = $"Worker {(taskId.Length > 8 ? taskId[..8] : taskId)} requests permission (expires in 5 minutes):\n{(message.GetProperty("details").GetRawText() is { Length: > 2000 } raw ? raw[..2000] + "…" : message.GetProperty("details").GetRawText())}" });
        var buttons = new FlowLayoutPanel { AutoSize = true };
        AddButton(buttons, "Approve once", async (_, _) => await Decide(true));
        AddButton(buttons, "Deny", async (_, _) => await Decide(false));
        panel.Controls.Add(buttons);
        PaintControls(panel);
        decisionControls[id] = panel;
        approvals.Controls.Add(panel);
        approvalsPage.Text = $"Approvals ({decisionControls.Count})";
        tray.ShowBalloonTip(3000, "myDot needs approval", "A worker is paused. Open myDot to review the exact request.", ToolTipIcon.Info);
        async Task Decide(bool allow)
        {
            buttons.Enabled = false;
            try { await runtime.SendAsync(new { type = "approve", id, allow, source = "human" }); }
            catch (Exception e) { Append("Approval", e.Message); buttons.Enabled = true; }
        }
    }

    private void LoadHotkey()
    {
        var path = Path.Combine(root, "data", "settings.json");
        try
        {
            if (File.Exists(path))
            {
                using var settings = JsonDocument.Parse(File.ReadAllText(path));
                modifiers = settings.RootElement.GetProperty("modifiers").GetUInt32();
                key = settings.RootElement.GetProperty("key").GetUInt32();
                shortcut = settings.RootElement.GetProperty("shortcut").GetString()!;
            }
            hotkey.Register(modifiers, key);
            shortcutHint.Text = $"Toggle: {shortcut}";
        }
        catch (Exception e) { Append("Hotkey", e.Message); }
        RegisterStopHotkey();
    }

    private bool stopHotkeyOk;
    private void RegisterStopHotkey()
    {
        var s = voice.Settings;
        try
        {
            stopHotkey.Register(s.StopModifiers, s.StopKey);
            stopHotkeyOk = true;
        }
        catch (Exception e)
        {
            stopHotkeyOk = false;
            var text = $"The global stop-speaking shortcut {s.StopShortcut} could not be registered ({e.Message}) Esc in this window and the STOP TALKING button still work. Choose another in Settings > Change stop-speaking shortcut.";
            Append("Stop shortcut", text);
            ShowWindow();
            MessageBox.Show(this, text, "myDot stop shortcut");
        }
        UpdateStopButton();
    }

    private void StyleStopButton()
    {
        stopSpeaking.FlatStyle = FlatStyle.Flat;
        stopSpeaking.BackColor = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(200, 30, 45);
        stopSpeaking.ForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White;
        stopSpeaking.FlatAppearance.BorderColor = Color.White;
        stopSpeaking.FlatAppearance.BorderSize = 2;
        stopSpeaking.FlatAppearance.MouseOverBackColor = Color.FromArgb(160, 20, 35);
        stopSpeaking.FlatAppearance.MouseDownBackColor = Color.FromArgb(120, 10, 25);
    }

    private void UpdateStopButton()
    {
        var s = voice.Settings;
        stopSpeaking.Text = stopHotkeyOk ? $"STOP TALKING\nEsc or {s.StopShortcut}" : "STOP TALKING\nEsc (global key unavailable)";
        stopSpeaking.Visible = voice.Speaking;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (StopSpeaking.IsStopKey(keyData & Keys.KeyCode, (keyData & Keys.Control) != 0, (keyData & Keys.Alt) != 0, (keyData & Keys.Shift) != 0) && voice.Speaking)
        {
            voice.Stop();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void ChangeStopHotkey()
    {
        using var dialog = new Form { Text = "myDot stop-speaking shortcut", Width = 480, Height = 160, StartPosition = FormStartPosition.CenterParent };
        var field = new TextBox { Dock = DockStyle.Top, ReadOnly = true, Text = $"Current: {voice.Settings.StopShortcut}. Press a new shortcut using Ctrl or Alt..." };
        dialog.Controls.Add(field);
        field.KeyDown += (_, e) =>
        {
            e.SuppressKeyPress = true;
            var next = (uint)((e.Alt ? 1 : 0) | (e.Control ? 2 : 0) | (e.Shift ? 4 : 0));
            var code = e.KeyCode;
            if (!StopSpeaking.IsValidShortcut(next, code)) return;
            var previous = voice.Settings;
            try
            {
                stopHotkey.Register(next, (uint)code);
                var updated = Clone(previous);
                updated.StopModifiers = next; updated.StopKey = (uint)code; updated.StopShortcut = StopSpeaking.Describe(next, code);
                voice.Apply(updated);
                stopHotkeyOk = true;
                UpdateStopButton();
                dialog.Close();
            }
            catch (Exception error)
            {
                field.Text = error.Message;
                try { stopHotkey.Register(previous.StopModifiers, previous.StopKey); } catch (Exception) { stopHotkeyOk = false; UpdateStopButton(); }
            }
        };
        PaintControls(dialog);
        dialog.ShowDialog(this);
    }

    // Handles supervisor voice tool requests (voice state and settings changes) and answers with a voice-response message.
    private void HandleVoiceRequest(JsonElement message)
    {
        var id = message.GetProperty("id").GetString()!;
        object? result = null; string? error = null;
        try
        {
            var action = message.GetProperty("action").GetString();
            var args = message.TryGetProperty("args", out var a) ? a : default;
            string? Str(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            double? Num(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            bool? Flag(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            var voices = voice.Voices();
            object State() => new
            {
                voices = voices.Select(v => new { id = v.Id, name = v.Name, gender = v.Male ? "male" : "female", selected = v.Id == voice.Selected()?.Id }).ToArray(),
                speed = voice.Settings.Speed, volume = voice.Settings.Volume, enabled = voice.Settings.Enabled
            };
            switch (action)
            {
                case "list": result = State(); break;
                case "set":
                {
                    var next = VoiceCommands.Apply(voices, voice.Settings,
                        new VoiceChange(Str("voice"), Str("gender"), Num("speed"), Str("speedAdjust"), Num("volume"), Str("volumeAdjust"), Flag("enabled")), out var changes);
                    if (changes.Count == 0) throw new ArgumentException("Nothing to change: give a voice, gender, speed, volume or enabled.");
                    voice.Apply(next);
                    voiceOn.Checked = voice.Settings.Enabled;
                    result = new { applied = changes, state = State() };
                    break;
                }
                case "sample":
                {
                    var name = Str("name") ?? "";
                    List<VoiceChoice> targets;
                    if (name.Trim().Equals("all", StringComparison.OrdinalIgnoreCase)) targets = voices.ToList();
                    else targets = new List<VoiceChoice> { VoiceCommands.Match(voices, name) ?? throw new ArgumentException($"No installed voice matches \"{name}\". Installed: {string.Join(", ", voices.Select(VoiceCommands.FirstName))}.") };
                    if (!voice.StartSamples(targets))
                        throw new InvalidOperationException("Not speaking: the microphone is open or transcribing. Close it first.");
                    result = new { speaking = targets.Select(t => t.Name).ToArray(), note = "Playing now; Stop, Esc or Ctrl+Alt+S ends it." };
                    break;
                }
                default: throw new ArgumentException("Unknown voice action.");
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException) { error = e.Message; }
        _ = SendVoiceResponseAsync(id, result, error);
    }

    // Sends the result or error for a runtime tool request (voice, listening, screen, control) back over the runtime bridge.
    private async Task SendVoiceResponseAsync(string id, object? result, string? error)
    {
        try { await runtime.SendAsync(new { type = "voice-response", id, result, error }); }
        catch (Exception e) { Append("Voice", "Could not answer the voice request: " + e.Message); }
    }

    private static VoiceSettings Clone(VoiceSettings s, bool? enabled = null) =>
        new()
        {
            Enabled = enabled ?? s.Enabled, VoiceId = s.VoiceId, Speed = s.Speed, Volume = s.Volume,
            StopModifiers = s.StopModifiers, StopKey = s.StopKey, StopShortcut = s.StopShortcut, Version = s.Version, GreetAtStartup = s.GreetAtStartup, FavorCompleteness = s.FavorCompleteness
        };

    private void ShowVoiceSettings()
    {
        var voices = voice.Voices();
        using var dialog = new Form { Text = "myDot voice", Width = 600, Height = 470, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 9, Padding = new Padding(14) };
        table.ColumnStyles.Add(new(SizeType.Absolute, 90)); table.ColumnStyles.Add(new(SizeType.Percent, 100));
        var enabled = new CheckBox { Text = "Speak supervisor replies aloud", Checked = voice.Settings.Enabled, AutoSize = true };
        var greet = new CheckBox { Text = "Speak a greeting at startup", Checked = voice.Settings.GreetAtStartup, AutoSize = true };
        var complete = new CheckBox { Text = "Favor completeness over speed (waits longer for slow voices instead of falling back)", Checked = voice.Settings.FavorCompleteness, AutoSize = true };
        var choices = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Voice" };
        foreach (var v in voices) choices.Items.Add(v);
        choices.DisplayMember = nameof(VoiceChoice.Name);
        if (voice.Selected() is { } current) choices.SelectedItem = voices.FirstOrDefault(v => v.Id == current.Id);
        var speed = new TrackBar { Minimum = 50, Maximum = 180, TickFrequency = 10, Value = (int)Math.Round(voice.Settings.Speed * 100), Dock = DockStyle.Fill, AccessibleName = "Speaking speed" };
        var volume = new TrackBar { Minimum = 0, Maximum = 100, TickFrequency = 10, Value = (int)Math.Round(voice.Settings.Volume * 100), Dock = DockStyle.Fill, AccessibleName = "Speaking volume" };
        var note = new Label { Dock = DockStyle.Fill, AutoSize = false, Text = voices.Count == 0 ? "No text-to-speech voice is installed. Replies stay on screen." : $"{voices.Count} voice(s). Kokoro (default: Heart) is preferred, then Piper, then Windows voices as fallback. Stop: Esc, the STOP TALKING button, or {voice.Settings.StopShortcut} anywhere." };
        VoiceSettings Candidate()
        {
            var c = Clone(voice.Settings);
            c.Enabled = enabled.Checked; c.GreetAtStartup = greet.Checked; c.FavorCompleteness = complete.Checked; c.VoiceId = (choices.SelectedItem as VoiceChoice)?.Id;
            c.Speed = speed.Value / 100.0; c.Volume = volume.Value / 100.0;
            return c;
        }
        var test = new Button { Text = "Test voice", AutoSize = true };
        test.Click += async (_, _) =>
        {
            if (recorder.IsOpen || transcribing) { MessageBox.Show(dialog, "The microphone is in use. Voice output is paused until it is closed.", "myDot voice"); return; }
            test.Enabled = false;
            try { await voice.TestAsync(Candidate()); } finally { test.Enabled = true; }
        };
        var save = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(cancel); buttons.Controls.Add(save); buttons.Controls.Add(test);
        table.Controls.Add(enabled, 0, 0); table.SetColumnSpan(enabled, 2);
        table.Controls.Add(new Label { Text = "Voice", AutoSize = true, Margin = new Padding(0, 8, 0, 0) }, 0, 3); table.Controls.Add(choices, 1, 3);
        table.Controls.Add(greet, 0, 2); table.SetColumnSpan(greet, 2);
        table.Controls.Add(complete, 0, 8); table.SetColumnSpan(complete, 2);
        table.Controls.Add(new Label { Text = "Speed", AutoSize = true, Margin = new Padding(0, 8, 0, 0) }, 0, 4); table.Controls.Add(speed, 1, 4);
        table.Controls.Add(new Label { Text = "Volume", AutoSize = true, Margin = new Padding(0, 8, 0, 0) }, 0, 5); table.Controls.Add(volume, 1, 5);
        table.Controls.Add(note, 0, 6); table.SetColumnSpan(note, 2);
        table.Controls.Add(buttons, 0, 7); table.SetColumnSpan(buttons, 2);
        dialog.Controls.Add(table);
        dialog.AcceptButton = save; dialog.CancelButton = cancel;
        PaintControls(dialog);
        if (dialog.ShowDialog(this) != DialogResult.OK) { voice.Stop(); return; }
        try
        {
            voice.Apply(Candidate());
            voiceOn.Checked = voice.Settings.Enabled;
        }
        catch (Exception e) { Append("Voice", e.Message); }
    }

    private void ChangeHotkey()
    {
        using var dialog = new Form { Text = "myDot hotkey", Width = 440, Height = 160, StartPosition = FormStartPosition.CenterParent };
        var field = new TextBox { Dock = DockStyle.Top, ReadOnly = true, Text = "Press a shortcut using Ctrl or Alt..." };
        dialog.Controls.Add(field);
        field.KeyDown += (_, e) =>
        {
            e.SuppressKeyPress = true;
            if (e.KeyCode is Keys.ControlKey or Keys.Menu or Keys.ShiftKey or Keys.F12 || (!e.Control && !e.Alt)) return;
            var nextModifiers = (uint)((e.Alt ? 1 : 0) | (e.Control ? 2 : 0) | (e.Shift ? 4 : 0));
            var nextKey = (uint)e.KeyCode;
            try
            {
                hotkey.Register(nextModifiers, nextKey);
                modifiers = nextModifiers; key = nextKey; shortcut = e.KeyData.ToString();
                File.WriteAllText(Path.Combine(root, "data", "settings.json"), JsonSerializer.Serialize(new { modifiers, key, shortcut }));
                shortcutHint.Text = $"Toggle: {shortcut}";
                dialog.Close();
            }
            catch (Exception error)
            {
                field.Text = error.Message;
                try { hotkey.Register(modifiers, key); } catch (Exception) { }
            }
        };
        PaintControls(dialog);
        dialog.ShowDialog(this);
    }

    private async Task RestartRuntimeAsync()
    {
        if (runtime.IsRunning) { Append("Runtime", "Runtime is already running. Cancel individual workers rather than restarting them."); return; }
        foreach (var control in decisionControls.Values) control.Dispose();
        decisionControls.Clear(); approvals.Controls.Clear();
        approvalsPage.Text = "Approvals (0)";
        try { await runtime.DisposeAsync(); runtime.Start(); }
        catch (Exception e) { Append("Runtime", e.Message); }
    }
    private void ShowWorkerLimits()
    {
        var current = WorkerSettings.LoadLimits(root);
        using var dialog = new Form { Text = "Worker limits", Width = 560, Height = 300, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 4, Padding = new Padding(10) };
        table.ColumnStyles.Add(new(SizeType.Percent, 100)); table.ColumnStyles.Add(new(SizeType.Absolute, 90));
        NumericUpDown Add(string text, int row, int min, int max, int value)
        {
            table.Controls.Add(new Label { Text = text, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, row);
            var box = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Dock = DockStyle.Fill, AccessibleName = text };
            table.Controls.Add(box, 1, row);
            return box;
        }
        var idle = Add("Minutes an idle worker stays open before it is parked (1-240)", 0, 1, 240, current.IdleMinutes);
        var warm = Add("Most idle workers kept open at once (0-6; 0 parks every worker when its turn ends)", 1, 0, 6, current.MaxWarm);
        var live = Add("Most workers open at once, running plus idle (1-12; at least the idle count)", 2, 1, 12, current.MaxLive);
        var note = new Label { Text = "A parked worker keeps its saved session and the supervisor can resume it; only memory is released. Applies to the next worker action, no restart needed.", Dock = DockStyle.Fill, AutoSize = false };
        table.Controls.Add(note, 0, 3); table.SetColumnSpan(note, 2);
        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 36 };
        dialog.Controls.Add(table); dialog.Controls.Add(ok);
        dialog.AcceptButton = ok;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var saved = WorkerSettings.SaveLimits(root, (int)idle.Value, (int)warm.Value, (int)live.Value);
            Append("Settings", $"Worker limits saved: idle {saved.IdleMinutes} min, {saved.MaxWarm} idle open, {saved.MaxLive} open in total.");
        }
        catch (Exception e) { Append("Settings", e.Message); }
    }
    // Once per installed version the supervisor model must answer a tiny request before this build reports itself healthy;
    // a build whose model is unavailable is then rolled back by the watchdog instead of staying installed.
    private void RequestModelCheck()
    {
        var version = Application.ProductVersion.Split('+')[0];
        if (UpdateSafety.ModelVerified(root, version)) { modelGateOpen = true; modelCheckCode = "ok"; return; }
        modelCheckCode = "checking";
        _ = Task.Run(async () =>
        {
            try { await runtime.SendAsync(new { type = "verify-model" }); }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { OnUi(() => modelCheckCode = "check-not-sent"); }
        });
    }
    private void OnModelCheck(JsonElement message)
    {
        var version = Application.ProductVersion.Split('+')[0];
        var ok = message.GetProperty("ok").GetBoolean();
        var hard = message.TryGetProperty("hard", out var h) && h.ValueKind == JsonValueKind.True;
        var code = message.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var text = message.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        modelCheckCode = ok ? "ok" : code;
        telemetry?.Event("model-check", ("ok", ok), ("code", code));
        if (ok) { UpdateSafety.WriteModelVerified(root, version); modelGateOpen = true; return; }
        Append($"{Edition.Current.EngineLabel} model", text);
        if (hard) UpdateSafety.WriteHealthFailure(root, version, code, text);
        else modelGateOpen = true; // inconclusive (timeout/network): not a reason to remove a build; checked again next start
    }
    private async Task ChangePinnedLoginAsync()
    {
        using var dialog = new Form { Text = "Copilot sign-in account", Width = 520, Height = 190, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
        var label = new Label { Text = "GitHub account myDot's Copilot sign-in is pinned to (independent of gh's active account):", Dock = DockStyle.Top, Height = 44, Padding = new Padding(8) };
        var box = new TextBox { Text = CopilotAuthSettings.Load(root), Dock = DockStyle.Top, AccessibleName = "Pinned GitHub login" };
        var ok = new Button { Text = "Save and restart runtime", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 36 };
        dialog.Controls.Add(ok); dialog.Controls.Add(box); dialog.Controls.Add(label);
        dialog.AcceptButton = ok;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try { CopilotAuthSettings.Save(root, box.Text.Trim()); }
        catch (Exception e) { Append("Settings", e.Message); return; }
        await RestartRuntimeAsync();
    }
    // Going private/closing dictation on lock, logoff or disconnect; listening may resume on unlock or reconnect.
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
        {
            listening.SetSystemPrivate("session locked", true);
            OnUi(async () => await StopRecordingAsync(false));
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            listening.SetSystemPrivate("session locked", false);
    }
    // Same as OnSessionSwitch for sleep (suspend) and wake (resume).
    private void OnPower(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            listening.SetSystemPrivate("sleeping", true);
            OnUi(async () => await StopRecordingAsync(false));
        }
        else if (e.Mode == PowerModes.Resume) listening.SetSystemPrivate("sleeping", false);
    }
    // Writes data\app-status.json (process, mic, speech, listening, window state; no conversation text) and reports build health once.
    private void SaveHealth()
    {
        if (exiting) return;
        // Tells the out-of-process watchdog (runtime\rollback-lib.ps1) that this build came up; without it a new build is rolled back.
        if (!healthyReported && UpdateSafety.ShouldReportHealthy(shownOnce, ready, listening.Initialised, modelGateOpen))
        {
            healthyReported = true;
            UpdateSafety.WriteHealthy(root, Application.ProductVersion.Split('+')[0]);
        }
        try
        {
            using var healthScope = Telemetry.Op("status-write");
            var status = new
            {
                pid = Environment.ProcessId, timestamp = DateTimeOffset.UtcNow, microphoneOpen = recorder.IsOpen,
                transcribing, speechReady = speech.Ready, speechProfile = speech.ActiveProfile?.Id,
                preparingSpeech, lastRecognitionMilliseconds, runtimeReady = ready, shortcut,
                version = Application.ProductVersion.Split('+')[0], gainEnforcementActive = recorder.IsOpen && gainMonitor.Enabled,
                microphoneDevice = recorder.DeviceName, gainCorrections = recorder.GainCorrections,
                windowState = WindowState.ToString(), windowWidth = Width, windowHeight = Height,
                windowVisible = Visible, activationCount, conversationEntries = history.Entries.Count,
                pendingRequests = history.Composer.Pending.Count, opensAtSignIn = StartupRegistration.Registered(root),
                listening = listening.Info.State.ToString(), listeningLabel = ListeningController.Label(listening.Info.State), listeningStreamOpen = listening.StreamOpen,
                copilotAuth = new { pinnedLogin = copilotAuth?.Login ?? CopilotAuthSettings.Load(root), signedIn = copilotAuth?.Ok, status = copilotAuth?.Code ?? "pending" },
                modelCheck = modelCheckCode,
                telemetry = telemetry?.Summary()
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(status);
            var path = Path.Combine(root, "data", "app-status.json");
            ConversationStore.Writer.Schedule(path, () => File.WriteAllBytes(path, bytes));
        }
        catch (IOException) { }
    }
    private void Exit() { exiting = true; Close(); }
    /// <summary>Immediately closes the dictation and listening microphones and discards the recording; safe to call from any thread (used on unhandled errors).</summary>
    internal void EmergencyCloseMicrophone()
    {
        recorder.Dispose();
        try { listening.Dispose(); } catch { }
        utterance?.Cancel();
        OnUi(() =>
        {
            recordingLimit.Stop(); gainMonitor.Stop();
            microphone.Text = "DICTATION MIC CLOSED - recording discarded after an error";
            microphone.BackColor = Color.Transparent;
            microphone.ForeColor = AppTheme.Ink;
            gainStatus.Text = "Input-level monitoring is off.";
            signal.Value = 0;
            signalStatus.Text = "Signal: microphone closed";
            toggle.Text = "Start dictating";
            UpdateListeningUi();
            discard.Enabled = false;
            SaveHealth();
        });
    }
    // A user close only minimizes; a real exit saves the window placement, stops hotkeys, timers, voice, microphone and runtime, flushes writes, then closes.
    private async void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (shutdownComplete) return;
        WindowPreferences.Save(root, this, restoreWindowState);
        if (!exiting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; WindowState = FormWindowState.Minimized; return; }
        e.Cancel = true;
        exiting = true;
        health.Stop(); recordingLimit.Stop(); gainMonitor.Stop();
        hotkey.Dispose(); stopHotkey.Dispose(); privacyHotkey.Dispose(); killHotkey.Dispose();
        lifetime.Cancel();
        voice.Shutdown();
        recorder.Dispose();
        listening.Dispose(); meeting.Dispose(); flash.Stop();
        piiIdle.Stop(); piiFilter.Dispose();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPower;
        tray.Visible = false;
        await runtime.DisposeAsync();
        await speech.DisposeAsync();
        telemetry?.Dispose(); Telemetry.Current = null;
        ConversationStore.Writer.Flush();
        tray.Dispose();
        appIcon.Dispose();
        shutdownComplete = true;
        Close();
    }
}
