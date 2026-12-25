// Always-on listening controller: microphone capture, VAD, local Whisper transcription, encrypted log and wake handling.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NAudio.Wave;

namespace MyDot;

/// <summary>Effective state of always-on listening.</summary>
internal enum ListenState { Off, NeedsConsent, Listening, Private, Paused, InMeeting, Dictating, NoMic }

/// <summary>Speech-to-text used for captured segments.</summary>
internal interface IListenTranscriber
{
    /// <summary>True when the model is loaded and can transcribe; segments stay queued while false.</summary>
    bool Ready { get; }
    /// <summary>Transcribes a 16 kHz mono WAV file and returns the text; may block.</summary>
    string Transcribe(string wavPath, CancellationToken token);
    /// <summary>Engine name reported in the status file.</summary>
    string Engine => "whisper";
    /// <summary>Optional engine detail reported in the status file.</summary>
    string EngineDetail => "";
}

/// <summary>Transcriber backed by the local Whisper model (<see cref="LocalSpeech"/>), biased with the edition's wake-word vocabulary.</summary>
internal sealed class LocalSpeechTranscriber(LocalSpeech speech) : IListenTranscriber
{
    public bool Ready => speech.Ready;
    public string Transcribe(string wavPath, CancellationToken token) => speech.TranscribeAsync(wavPath, token, WakeWord.VocabularyPrompt).GetAwaiter().GetResult();
}

/// <summary>Dependencies and paths for <see cref="ListeningController"/>; fakes can be supplied for tests.</summary>
internal sealed class ListeningOptions
{
    public required string Directory { get; init; }       // data\listening
    public required string SettingsPath { get; init; }    // data\listening-settings.json
    public required string StatusPath { get; init; }      // data\listening-status.json
    /// <summary>Opens the microphone capture endpoint.</summary>
    public required Func<IMicrophoneEndpoint> OpenEndpoint { get; init; }
    /// <summary>Returns the current default capture device id, or null if unknown.</summary>
    public Func<string?> DefaultDeviceId { get; init; } = () => null;
    public required IListenTranscriber Transcriber { get; init; }
    public required IMeetingProbe Meeting { get; init; }
    /// <summary>True while the app itself is speaking; heard segments are then not treated as wake requests.</summary>
    public Func<bool> AppSpeaking { get; init; } = () => false;
    /// <summary>True during push-to-talk dictation, which pauses listening and transcription.</summary>
    public Func<bool> Dictating { get; init; } = () => false;
    /// <summary>Clock, replaceable in tests.</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.Now;
    /// <summary>When false, no worker thread or timer is started (tests drive the controller directly).</summary>
    public bool StartWorker { get; init; } = true;
    /// <summary>Called with the final request text when a wake request is ready to deliver.</summary>
    public Action<string>? OnWake { get; init; }
    // Optional keyword-spotter + Silero vote (null when the setting is off or models are missing).
    public Func<short[], bool>? WakeVote { get; init; }
}

/// <summary>Current listening state with its display label and a detail string.</summary>
internal sealed record ListenStatusInfo(ListenState State, string Label, string Detail);

// Always-on listening: capture -> VAD -> bounded queue -> local Whisper -> encrypted log. UI-agnostic and self-tested with fakes.
// Transcripts are only ever DATA. The single path to a request is WakeTracker on a LIVE segment.
/// <summary>Runs always-on listening: audio is processed locally, every transcribed segment is written to the encrypted log, and only live wake matches become requests.</summary>
internal sealed class ListeningController : IDisposable
{
    private const int QueueLimit = 8;
    private static readonly TimeSpan SelfSpeechTail = TimeSpan.FromSeconds(1);
    private static readonly Regex Annotations = new(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*|♪+", RegexOptions.Compiled);
    private static readonly HashSet<string> Hallucinations = new(StringComparer.OrdinalIgnoreCase)
        { "you", "thank you", "thanks", "thanks for watching", "bye", "okay", "ok", "so", "the end", "oh" };

    private sealed class Capture(IMicrophoneEndpoint endpoint, string? deviceId)
    {
        public IMicrophoneEndpoint Endpoint { get; } = endpoint;
        public string? DeviceId { get; } = deviceId;
        public volatile bool Closed;
        public DateTimeOffset Opened;
    }
    private sealed record Queued(SpeechSegment Segment, DateTimeOffset EndedAt, int Epoch);

    private readonly ListeningOptions o;
    private readonly ListeningLog log;
    private readonly object sync = new();
    private readonly object vadLock = new();
    private readonly EnergyVad vad = new();
    private readonly WakeTracker wake = new();
    private readonly MeetingGate meetingGate = new();
    private readonly Queue<Queued> queue = new();
    private readonly SemaphoreSlim work = new(0);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Thread? worker;
    private readonly System.Threading.Timer? timer;
    private readonly HashSet<string> systemReasons = new();
    private readonly Stopwatch uptime = Stopwatch.StartNew();

    private ListeningSettings settings;
    private Capture? capture;
    private CancellationTokenSource inflight = new();
    private int epoch;
    private ListenState state = ListenState.Off;
    private string detail = "";
    private DateTimeOffset suppressUntil;
    private DateTimeOffset nextOpen;
    private int openBackoffSeconds = 1;
    private DateTimeOffset lastGainCheck, lastDeviceCheck, lastStatusWrite, lastRetention;
    private string? lastStatusJson;
    private string lastMeetingReason = "";
    private bool disposed;
    private TimeSpan lastCpu = Process.GetCurrentProcess().TotalProcessorTime;
    private DateTimeOffset lastCpuAt = DateTimeOffset.UtcNow;
    private double cpuPercent;

    // Statistics (status file)
    private long blocks, silentBlocks, gaps, deviceChanges, reopens, captureErrors, gainCorrections, segments, transcribed, dropped, wakeRequests, droppedEmpty, droppedNonSpeech;
    private long silentAtStart = -1, firstSignalMs = -1;
    private double maxGapMs, lastLatencyMs, avgLatencyMs;
    private DateTimeOffset lastBlock, lastSegmentAt;
    private string lastError = "";

    /// <summary>Raised when the state or an open request changes.</summary>
    public event Action? StateChanged;
    /// <summary>The encrypted transcript log.</summary>
    public ListeningLog Log => log;
    /// <summary>Current listening state.</summary>
    public ListenState State { get { lock (sync) return state; } }
    /// <summary>Current state with label and detail.</summary>
    public ListenStatusInfo Info { get { lock (sync) return new(state, Label(state), detail); } }
    /// <summary>True while a microphone capture is open.</summary>
    public bool StreamOpen { get { lock (sync) return capture != null; } }
    // True once Reconcile has decided the first listening state (used by the post-update health check).
    public bool Initialised { get; private set; }
    /// <summary>Segments waiting for transcription.</summary>
    public int QueueDepth { get { lock (queue) return queue.Count; } }
    /// <summary>Count of segments dropped because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref dropped);
    /// <summary>The live settings object (changes should go through <see cref="Configure"/>).</summary>
    public ListeningSettings Settings { get { lock (sync) return settings; } }

    /// <summary>Loads settings, cleans temporary files, applies log retention and, unless <see cref="ListeningOptions.StartWorker"/> is false, starts the transcription worker and a 500 ms reconcile timer.</summary>
    public ListeningController(ListeningOptions options)
    {
        o = options;
        Directory.CreateDirectory(o.Directory);
        log = new ListeningLog(o.Directory);
        settings = ListeningSettings.Load(o.SettingsPath);
        CleanTemporary();
        Maintenance(force: true);
        if (o.StartWorker)
        {
            worker = new Thread(WorkerLoop) { IsBackground = true, Name = "myDot listening transcriber", Priority = ThreadPriority.BelowNormal };
            worker.Start();
            timer = new System.Threading.Timer(_ => { try { Reconcile(true); } catch { } }, null, 500, 500);
        }
    }

    private bool lastFollowUp, lastRequestOpen;
    private int busy;
    private long speechSeenTicks;
    private string? pendingText;
    private DateTimeOffset pendingOpened, pendingActivity;
    private string pendingReason = "";

    // True while a wake request is open and the rest of the sentence is still being collected.
    public bool RequestOpen { get { lock (sync) return state == ListenState.Listening && pendingText != null; } }

    /// <summary>How long raw VAD energy may defer a pending request past the last transcribed speech when the text looks unfinished.</summary>
    internal static readonly TimeSpan VadHoldLimit = TimeSpan.FromSeconds(6);
    /// <summary>The same deferral when the pending text ends a sentence (. ? !).</summary>
    internal static readonly TimeSpan VadHoldComplete = TimeSpan.FromSeconds(0.5);

    private TimeSpan EndPause => TimeSpan.FromSeconds(Math.Clamp(settings.RequestEndSeconds, 0, 30));

    private void CancelPendingLocked() { pendingText = null; pendingReason = ""; }

    // Submits the open request as one combined turn once the speaker has paused long enough (or after 60 s).
    /// <summary>Delivers an open request through <see cref="ListeningOptions.OnWake"/> once speech has paused for the configured request-end time, or after <see cref="ListeningSettings.MaxRequestSeconds"/>; cancels it if listening is no longer active.</summary>
    public void PollRequest()
    {
        string? send;
        string reason;
        DateTimeOffset at;
        lock (sync)
        {
            if (pendingText == null) return;
            if (state != ListenState.Listening) { CancelPendingLocked(); return; }
            var now = o.Now();
            var pause = EndPause;
            var activity = pendingActivity;
            var seenTicks = Interlocked.Read(ref speechSeenTicks);
            if (seenTicks > 0)
            {
                var seen = new DateTimeOffset(new DateTime(seenTicks, DateTimeKind.Utc), TimeSpan.Zero) - EnergyVad.Hangover;
                // Raw VAD energy (a TV, a fan, room talk) may defer the request only briefly past the last transcribed speech;
                // otherwise continuous noise held it open until privacy or the 60 s cap dropped it undelivered.
                // A finished sentence ("...?") only waits briefly for more speech; an unfinished one waits longer.
                var complete = pendingText.TrimEnd().EndsWith('.') || pendingText.TrimEnd().EndsWith('?') || pendingText.TrimEnd().EndsWith('!');
                var limit = activity + (complete ? VadHoldComplete : VadHoldLimit);
                if (seen > activity) activity = seen < limit ? seen : limit;
            }
            bool idle;
            lock (queue) idle = queue.Count == 0 && busy == 0;
            var due = now - pendingOpened >= TimeSpan.FromSeconds(ListeningSettings.MaxRequestSeconds)
                || (pause <= TimeSpan.Zero) || (idle && now - activity >= pause);
            if (!due) return;
            send = pendingText; reason = pendingReason; at = now;
            CancelPendingLocked();
            lastWakeRaw = send.Length > 500 ? send[..500] : send;
            lastWakeReason = reason;
            lastWakeAt = at;
        }
        Interlocked.Increment(ref wakeRequests);
        o.OnWake?.Invoke(send);
        StateChanged?.Invoke();
    }

    // True while a reply has finished and speech without the wake name is still treated as a follow-up.
    public bool FollowUpActive { get { lock (sync) return state == ListenState.Listening && wake.FollowUpActive(o.Now()); } }

    // Called when the supervisor's reply to a wake request is finished.
    /// <summary>Opens the follow-up window (capped at 600 s) if listening and the follow-up setting is above 0, then re-evaluates state.</summary>
    public void ReplyFinished()
    {
        int seconds;
        lock (sync) seconds = state == ListenState.Listening ? settings.FollowUpSeconds : 0;
        if (seconds > 0) wake.ReplyFinished(o.Now(), TimeSpan.FromSeconds(Math.Min(seconds, 600)));
        Reconcile(false);
    }

    /// <summary>Upper-case status label for a state, as shown in the UI.</summary>
    public static string Label(ListenState s) => s switch
    {
        ListenState.Listening => "LISTENING",
        ListenState.Private => "PRIVATE",
        ListenState.Paused or ListenState.Dictating => "PAUSED",
        ListenState.InMeeting => "IN MEETING (private)",
        ListenState.NeedsConsent => "LISTENING OFF (notice pending)",
        ListenState.NoMic => "NO MIC (not listening)",
        _ => "LISTENING OFF"
    };

    private string TempDirectory => Path.Combine(o.Directory, "tmp");
    private string DebugDirectory => Path.Combine(o.Directory, "debug");

    // ---- commands -------------------------------------------------------------------------------------------

    /// <summary>Turns the Listening setting on or off and persists it.</summary>
    public void SetEnabled(bool on) { lock (sync) { settings.Enabled = on; Save(); } Reconcile(false); }

    /// <summary>Flips privacy mode (clearing any timed pause when turning it on) and returns the new value.</summary>
    public bool TogglePrivacy()
    {
        bool now;
        lock (sync) { settings.Privacy = !settings.Privacy; now = settings.Privacy; if (now) settings.PausedUntilUtc = null; Save(); }
        Reconcile(false);
        return now;
    }

    /// <summary>Sets privacy mode explicitly; no-op if unchanged.</summary>
    public void SetPrivacy(bool on) { lock (sync) { if (settings.Privacy == on) return; settings.Privacy = on; Save(); } Reconcile(false); }

    /// <summary>Pauses listening for <paramref name="minutes"/> (capped at 720), or indefinitely when null or not positive.</summary>
    public void Pause(double? minutes)
    {
        lock (sync)
        {
            if (minutes is > 0) { settings.PausedUntilUtc = o.Now().UtcDateTime.AddMinutes(Math.Min(minutes.Value, 720)); settings.PausedIndefinitely = false; }
            else { settings.PausedUntilUtc = null; settings.PausedIndefinitely = true; }
            Save();
        }
        Reconcile(false);
    }

    // Ends a pause only; privacy, meeting policy and the Listening setting are the user's alone to lift.
    public void Resume() { lock (sync) { settings.PausedUntilUtc = null; settings.PausedIndefinitely = false; Save(); } Reconcile(false); }

    /// <summary>Applies and persists a settings change under the controller's lock, then re-evaluates state.</summary>
    public void Configure(Action<ListeningSettings> change) { lock (sync) { change(settings); Save(); } Reconcile(false); }

    /// <summary>Records (once) that the user acknowledged the listening notice; listening cannot start before this.</summary>
    public void AcknowledgeConsent() { lock (sync) { settings.ConsentAcknowledgedUtc ??= DateTime.UtcNow; Save(); } Reconcile(false); }

    /// <summary>Adds or removes a named system reason (such as a locked session) that forces private mode; when the last reason clears and resume-after-unlock is off, privacy stays on.</summary>
    public void SetSystemPrivate(string reason, bool on)
    {
        lock (sync)
        {
            if (on) systemReasons.Add(reason);
            else if (systemReasons.Remove(reason) && systemReasons.Count == 0 && !settings.ResumeAfterUnlock && !settings.Privacy) { settings.Privacy = true; Save(); }
        }
        Reconcile(false);
    }

    /// <summary>Deletes transcript logs: scope "all" removes every day plus kept debug audio; anything else removes today's log. Returns the count removed and the scope applied.</summary>
    public (int Removed, string Scope) Delete(string scope)
    {
        var today = DateOnly.FromDateTime(o.Now().LocalDateTime);
        if (scope == "all")
        {
            var removed = log.DeleteAll();
            DeleteDirectoryFiles(DebugDirectory);
            return (removed, "all");
        }
        var one = log.DeleteDay(today) ? 1 : 0;
        return (one, "today");
    }

    /// <summary>Reads decrypted log entries for a local day; see <see cref="ListeningLog.ReadDay"/>.</summary>
    public LogReadResult Read(DateOnly day, TimeOnly? start, TimeOnly? end, string? query) => log.ReadDay(day, start, end, query);

    private void Save() { try { settings.Save(o.SettingsPath); } catch (IOException) { } }

    // ---- state machine --------------------------------------------------------------------------------------

    // Decides the desired state and opens/closes the capture to match. Closing is immediate; opening only when allowOpen.
    public void Reconcile(bool allowOpen)
    {
        if (disposed) return;
        Capture? toClose = null;
        var changed = false;
        lock (sync)
        {
            var now = o.Now();
            if (settings.PausedUntilUtc is { } until && until <= now.UtcDateTime) { settings.PausedUntilUtc = null; Save(); }
            var signal = o.Meeting.Current;
            var decision = MeetingPolicy.Decide(settings.MeetingPolicy, signal);
            var inMeetingPrivate = meetingGate.Update(decision.Listen);
            lastMeetingReason = decision.Reason;

            ListenState desired;
            string why;
            if (!settings.Enabled) (desired, why) = (ListenState.Off, "Listening mode is off in settings");
            else if (settings.ConsentAcknowledgedUtc == null) (desired, why) = (ListenState.NeedsConsent, "waiting for the recording notice to be acknowledged");
            else if (settings.Privacy) (desired, why) = (ListenState.Private, "privacy mode (hotkey)");
            else if (systemReasons.Count > 0) (desired, why) = (ListenState.Private, "private: " + string.Join(", ", systemReasons));
            else if (settings.PausedIndefinitely || settings.PausedUntilUtc != null) (desired, why) = (ListenState.Paused, settings.PausedUntilUtc is { } u ? $"paused until {u.ToLocalTime():HH:mm}" : "paused until resumed");
            else if (inMeetingPrivate) (desired, why) = (ListenState.InMeeting, $"{signal.App} meeting: {lastMeetingReason}");
            else if (o.Dictating()) (desired, why) = (ListenState.Dictating, "push-to-talk dictation is active");
            else (desired, why) = (ListenState.Listening, "");

            if (desired == ListenState.Listening)
            {
                if (capture == null)
                {
                    if (allowOpen && now >= nextOpen)
                    {
                        if (TryOpen(now, out why)) openBackoffSeconds = 1;
                        else { desired = ListenState.NoMic; nextOpen = now.AddSeconds(openBackoffSeconds); openBackoffSeconds = Math.Min(30, openBackoffSeconds * 2); }
                    }
                    else { desired = ListenState.NoMic; why = allowOpen ? detail : "opening the microphone"; }
                }
                if (capture != null)
                {
                    CheckStream(now);
                    if (capture == null) { desired = ListenState.NoMic; why = detail; }
                }
            }
            else
            {
                toClose = capture; capture = null;
                if (toClose != null) toClose.Closed = true;
                if (toClose != null || state != desired)
                {
                    lock (vadLock) vad.Reset();
                    if (desired != ListenState.Dictating) DiscardUnsaved();
                }
                if (desired != ListenState.Dictating) wake.Reset();
                wake.CancelFollowUp();
                CancelPendingLocked();
                openBackoffSeconds = 1; nextOpen = default;
            }

            changed = desired != state || why != detail;
            var followUp = desired == ListenState.Listening && wake.FollowUpActive(now);
            if (settings.FollowUpSeconds <= 0) { wake.CancelFollowUp(); followUp = false; }
            if (followUp != lastFollowUp) { lastFollowUp = followUp; changed = true; }
            var requestOpen = desired == ListenState.Listening && pendingText != null;
            if (requestOpen != lastRequestOpen) { lastRequestOpen = requestOpen; changed = true; }
            state = desired; detail = why;
            Initialised = true;
            if (disposed) return;
        }
        if (toClose != null) CloseCapture(toClose);
        if (changed) StateChanged?.Invoke();
        PollRequest();
        MaybeWriteStatus(changed);
        Maintenance(force: false);
    }

    private bool TryOpen(DateTimeOffset now, out string why)
    {
        why = "";
        IMicrophoneEndpoint? endpoint = null;
        try
        {
            var id = o.DefaultDeviceId();
            endpoint = o.OpenEndpoint();
            if (endpoint.Muted) { why = "the microphone is muted in Windows; myDot will not unmute it"; endpoint.Dispose(); lastError = why; return false; }
            endpoint.Level = 1.0f; // 100% gain lock
            if (endpoint.Level < 0.99f) { why = "microphone gain could not be held at 100%"; endpoint.Dispose(); lastError = why; return false; }
            var created = new Capture(endpoint, id) { Opened = now };
            endpoint.Input.DataAvailable += (_, e) => OnData(created, e.Buffer, e.BytesRecorded);
            endpoint.Input.RecordingStopped += (_, e) => OnStopped(created, e.Exception);
            blocks = 0; silentBlocks = 0; silentAtStart = -1; firstSignalMs = -1; lastBlock = default;
            capture = created;
            endpoint.Input.StartRecording();
            if (reopensPending) { reopens++; reopensPending = false; }
            return true;
        }
        catch (Exception error)
        {
            why = "microphone could not be opened: " + error.Message;
            lastError = why; captureErrors++;
            var failed = capture; capture = null;
            try { if (failed != null) failed.Closed = true; (failed?.Endpoint ?? endpoint)?.Dispose(); } catch { }
            return false;
        }
    }

    private bool reopensPending;

    private void CheckStream(DateTimeOffset now)
    {
        var c = capture!;
        if (now - lastGainCheck >= TimeSpan.FromMilliseconds(450))
        {
            lastGainCheck = now;
            try
            {
                if (c.Endpoint.Muted) { LoseStream(c, "microphone was muted in Windows"); return; }
                if (c.Endpoint.Level < 0.99f) { c.Endpoint.Level = 1.0f; gainCorrections++; }
            }
            catch (Exception error) { LoseStream(c, "gain check failed: " + error.Message); return; }
        }
        if (now - lastDeviceCheck >= TimeSpan.FromSeconds(2))
        {
            lastDeviceCheck = now;
            var id = o.DefaultDeviceId();
            if (id != null && c.DeviceId != null && id != c.DeviceId) { deviceChanges++; LoseStream(c, "default microphone changed"); return; }
            // Data should arrive ~10 times a second; a long silence from a running stream means the device stalled.
            if (lastBlock != default && now - lastBlock > TimeSpan.FromSeconds(5)) { LoseStream(c, "capture stalled"); return; }
        }
    }

    // Called under sync: drops the stream so the next tick reopens it (device reset / change).
    private void LoseStream(Capture c, string why)
    {
        if (capture != c) return;
        capture = null; c.Closed = true; lastError = why; captureErrors++; reopensPending = true; detail = why;
        lock (vadLock) vad.Reset();
        ThreadPool.QueueUserWorkItem(_ => CloseCapture(c));
    }

    private void OnStopped(Capture c, Exception? error)
    {
        if (c.Closed) return;
        lock (sync) { if (capture == c) LoseStream(c, error != null ? "capture error: " + error.Message : "capture stopped unexpectedly"); }
    }

    private static void CloseCapture(Capture c)
    {
        c.Closed = true;
        try { c.Endpoint.Input.StopRecording(); } catch { }
        try { c.Endpoint.Dispose(); } catch { }
    }

    private void DiscardUnsaved()
    {
        epoch++;
        try { inflight.Cancel(); } catch { }
        inflight = new CancellationTokenSource();
        lock (queue) queue.Clear();
    }

    // ---- capture callback (WASAPI thread: no I/O, no blocking) ----------------------------------------------

    private void OnData(Capture c, byte[] buffer, int count)
    {
        if (c.Closed || count <= 0) return;
        try
        {
            var now = o.Now();
            blocks++;
            var seconds = count / 32000.0;
            if (lastBlock != default)
            {
                var gap = (now - lastBlock).TotalMilliseconds - seconds * 1000;
                if (gap > 250) { gaps++; maxGapMs = Math.Max(maxGapMs, gap); }
            }
            lastBlock = now;
            var silent = true;
            for (var i = 1; i < count; i += 2) if (buffer[i] != 0 || buffer[i - 1] != 0) { silent = false; break; }
            if (silent) silentBlocks++;
            if (silentAtStart < 0 && !silent) { silentAtStart = silentBlocks; firstSignalMs = (long)(now - c.Opened).TotalMilliseconds; }

            if (o.AppSpeaking()) suppressUntil = now + SelfSpeechTail;
            if (now < suppressUntil) { lock (vadLock) vad.Reset(); wake.Reset(); wake.ExtendFollowUp(suppressUntil); return; }

            List<SpeechSegment> done;
            bool inSpeech;
            lock (vadLock) { done = vad.Feed(buffer.AsSpan(0, count)); inSpeech = vad.InSpeech; }
            if (inSpeech) Interlocked.Exchange(ref speechSeenTicks, now.UtcDateTime.Ticks);
            foreach (var segment in done) Enqueue(segment, now);
        }
        catch (Exception error) { lastError = "capture callback: " + error.Message; }
    }

    private void Enqueue(SpeechSegment segment, DateTimeOffset endedAt)
    {
        lock (queue)
        {
            if (state != ListenState.Listening) return;
            while (queue.Count >= QueueLimit) { queue.Dequeue(); Interlocked.Increment(ref dropped); }
            queue.Enqueue(new Queued(segment, endedAt, epoch));
            segments++;
        }
        work.Release();
    }

    // ---- transcription worker -------------------------------------------------------------------------------

    private void WorkerLoop()
    {
        while (!shutdown.IsCancellationRequested)
        {
            try { work.Wait(shutdown.Token); } catch (OperationCanceledException) { return; }
            try
            {
                while (!shutdown.IsCancellationRequested && !DrainOnce())
                    shutdown.Token.WaitHandle.WaitOne(250); // dictation or model not ready: keep segments queued
            }
            catch (Exception error) { lastError = "transcription: " + error.Message; }
            shutdown.Token.WaitHandle.WaitOne(100); // duty cycle keeps CPU bounded between segments
        }
    }

    // Processes one queued segment. Returns false when it had to wait (dictating, model not ready).
    public bool DrainOnce()
    {
        if (o.Dictating() || !o.Transcriber.Ready) { lock (queue) return queue.Count == 0; }
        Queued? item;
        lock (queue) { item = queue.Count > 0 ? queue.Dequeue() : null; if (item != null) busy++; }
        if (item == null) return true;
        try
        {
            if (item.Epoch != epoch) return true;
            Transcribe(item);
        }
        finally { lock (queue) busy--; }
        return true;
    }

    private void Transcribe(Queued item)
    {
        Directory.CreateDirectory(TempDirectory);
        var path = Path.Combine(TempDirectory, Guid.NewGuid().ToString("N") + ".wav");
        CancellationToken token;
        lock (sync) token = inflight.Token;
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1)))
            {
                var bytes = new byte[item.Segment.Samples.Length * 2];
                Buffer.BlockCopy(item.Segment.Samples, 0, bytes, 0, bytes.Length);
                writer.Write(bytes, 0, bytes.Length);
            }
            var clock = Stopwatch.StartNew();
            var text = o.Transcriber.Transcribe(path, token);
            lastLatencyMs = clock.Elapsed.TotalMilliseconds;
            avgLatencyMs = avgLatencyMs == 0 ? lastLatencyMs : avgLatencyMs * 0.8 + lastLatencyMs * 0.2;
            if (token.IsCancellationRequested || item.Epoch != epoch) return;
            if (KeepAudio()) KeepDebugCopy(path);
            Complete(item, text);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { lastError = "transcription: " + error.Message; }
        finally { try { File.Delete(path); } catch { } }
    }

    private bool KeepAudio() { lock (sync) return settings.KeepAudio; }

    private void KeepDebugCopy(string path)
    {
        try
        {
            Directory.CreateDirectory(DebugDirectory);
            File.Copy(path, Path.Combine(DebugDirectory, o.Now().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".wav"), true);
        }
        catch (IOException) { }
    }

    /// <summary>Strips annotations such as [..], (..), *..* and music notes, collapses whitespace, and returns "" for empty text or for known filler hallucinations ("you", "thank you", ...) in segments shorter than 2.5 s.</summary>
    internal static string Clean(string raw, TimeSpan duration)
    {
        var text = Regex.Replace(Annotations.Replace(raw ?? "", " "), @"\s+", " ").Trim();
        if (text.Length == 0) return "";
        var bare = text.Trim(' ', '.', ',', '!', '?');
        if (bare.Length == 0) return "";
        if (duration < TimeSpan.FromSeconds(2.5) && Hallucinations.Contains(bare)) return "";
        return text;
    }

    // A finished live segment: log it (always), then let the wake tracker decide whether it is a request.
    private void Complete(Queued item, string raw)
    {
        var text = Clean(raw, item.Segment.Duration);
        if (text.Length == 0)
        {
            // Explains captured-vs-logged gaps: nothing recognised, or only annotations/known hallucinations.
            if (string.IsNullOrWhiteSpace(raw)) Interlocked.Increment(ref droppedEmpty); else Interlocked.Increment(ref droppedNonSpeech);
            return;
        }
        var wakeHits = WakeWord.MatchAll(text);
        var wakeMatched = wakeHits.Count > 0;
        var voted = false;
        if (!wakeMatched && o.WakeVote is { } vote)
            try { voted = vote(item.Segment.Samples); } catch { voted = false; }
        var startedAt = item.EndedAt - item.Segment.Duration;
        var signal = o.Meeting.Current;
        var context = signal.Detected ? $"meeting:{signal.App}:{(signal.Recording == RecordingState.On ? "recording-on" : "recording-not-confirmed")}" : "no-meeting";
                context += wakeMatched ? ";wake:matched" : voted ? ";wake:vote" : ";wake:none";
        try { log.Append(startedAt, "mic", context, text); } catch (Exception error) { lastError = "log write: " + error.Message; }
        Interlocked.Increment(ref transcribed);
        lastSegmentAt = o.Now();
        var requests = new List<string>();
        lock (sync)
        {
            if (state != ListenState.Listening || item.Epoch != epoch || o.AppSpeaking() || o.Now() < suppressUntil) { return; }
            var segmentActivity = item.EndedAt - EnergyVad.Hangover;
            if (pendingText != null)
            {
                // The wake request is still open: this segment is its continuation, not a new request.
                // A repeat of the open request (John saying it again) must neither be appended nor restart the end-of-speech wait.
                var seenWords = WakeNorm(pendingText);
                var newWords = WakeNorm(WakeWord.MatchAll(text) is { Count: > 0 } h && h[0].Request.Length > 0 ? h[0].Request : text);
                if (newWords.Count > 0 && newWords.All(seenWords.Contains)) { /* repeat */ }
                else
                {
                    pendingText += " " + text;
                    if (segmentActivity > pendingActivity) pendingActivity = segmentActivity;
                }
            }
            else
            {
                var result = wake.ProcessSegment(text, o.Now());
                foreach (var hit in result.Requests) requests.Add(hit.Request);
                if (voted && requests.Count == 0 && !result.Armed) wake.ArmFromVote(o.Now());
                if (requests.Count > 0)
                {
                    pendingText = string.Join(" ", requests);
                    pendingOpened = o.Now();
                    pendingActivity = segmentActivity;
                    pendingReason = result.Requests[0].Reason + (result.Requests.Count > 1 ? $" (+{result.Requests.Count - 1} more)" : "");
                }
            }
        }
        PollRequest();
        if (requests.Count > 0) StateChanged?.Invoke();
    }
    private static HashSet<string> WakeNorm(string t) =>
        t.ToLowerInvariant().Split(new[] { ' ', ',', '.', '!', '?', ';', ':', '\'', '’' }, StringSplitOptions.RemoveEmptyEntries).ToHashSet();
    private string? lastWakeRaw, lastWakeReason;
    private DateTimeOffset lastWakeAt;

    internal void CompleteForTest(SpeechSegment segment, string raw) => Complete(new Queued(segment, o.Now(), epoch), raw);
    internal void EnqueueForTest(SpeechSegment segment) => Enqueue(segment, o.Now());

    // ---- housekeeping ---------------------------------------------------------------------------------------

    private void CleanTemporary()
    {
        DeleteDirectoryFiles(TempDirectory);
        DeleteExpiredDebug();
    }

    private static void DeleteDirectoryFiles(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.GetFiles(directory)) try { File.Delete(file); } catch (IOException) { }
    }

    private void DeleteExpiredDebug()
    {
        if (!Directory.Exists(DebugDirectory)) return;
        foreach (var file in Directory.GetFiles(DebugDirectory))
            try { if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-24)) File.Delete(file); } catch (IOException) { }
    }

    private void Maintenance(bool force)
    {
        var now = o.Now();
        if (!force && now - lastRetention < TimeSpan.FromHours(6)) return;
        lastRetention = now;
        try { log.ApplyRetention(DateOnly.FromDateTime(now.LocalDateTime)); DeleteExpiredDebug(); } catch (Exception error) { lastError = "retention: " + error.Message; }
    }

    // ---- status ---------------------------------------------------------------------------------------------

    private void SampleCpu()
    {
        var wallMs = (DateTimeOffset.UtcNow - lastCpuAt).TotalMilliseconds;
        if (wallMs <= 4000) return;
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        cpuPercent = Math.Round((cpu - lastCpu).TotalMilliseconds / wallMs / Environment.ProcessorCount * 100, 2);
        lastCpu = cpu; lastCpuAt = DateTimeOffset.UtcNow;
    }

    /// <summary>One-line text summary of state, queue, latency, meeting and microphone statistics.</summary>
    public string StatusLine()
    {
        var signal = o.Meeting.Current;
        lock (sync)
        {
            SampleCpu();
            var last = lastSegmentAt == default ? "none yet" : lastSegmentAt.ToString("HH:mm:ss");
            var meetingText = signal.Detected ? $"{signal.App} call detected - {lastMeetingReason} ({signal.Evidence})" : "no meeting detected";
            return $"{Label(state)}: {detail}\nLast segment {last}; queue {QueueDepth}; dropped {Interlocked.Read(ref dropped)}; model latency {lastLatencyMs:0} ms; segments logged {transcribed}\n" +
                   $"Meeting: {meetingText}\nMic: {blocks} blocks, {gaps} gaps (max {maxGapMs:0} ms), {deviceChanges} device changes, {reopens} reopens, {captureErrors} errors, {gainCorrections} gain corrections; app CPU ~{cpuPercent}%";
        }
    }

    /// <summary>Snapshot of state and counters, serialized to the local status file; includes the last wake request text.</summary>
    public object StatusObject()
    {
        var signal = o.Meeting.Current;
        lock (sync)
        {
            SampleCpu();
            return new
            {
                state = state.ToString(),
                label = Label(state),
                detail,
                listeningEnabled = settings.Enabled,
                privacy = settings.Privacy,
                pausedUntil = settings.PausedUntilUtc?.ToLocalTime().ToString("o"),
                pausedIndefinitely = settings.PausedIndefinitely,
                streamOpen = capture != null,
                lastSegmentTime = lastSegmentAt == default ? null : lastSegmentAt.ToString("o"),
                queueDepth = QueueDepth,
                droppedSegments = Interlocked.Read(ref dropped),
                segmentsCaptured = segments,
                segmentsLogged = transcribed,
                segmentsDroppedEmpty = Interlocked.Read(ref droppedEmpty),
                segmentsDroppedNonSpeech = Interlocked.Read(ref droppedNonSpeech),
                wakeRequests,
                lastWakeRaw,
                lastWakeReason,
                lastWakeTime = lastWakeAt == default ? null : lastWakeAt.ToString("o"),
                modelLatencyMs = Math.Round(lastLatencyMs),
                averageModelLatencyMs = Math.Round(avgLatencyMs),
                speechReady = o.Transcriber.Ready,
                engine = new { active = o.Transcriber.Engine, detail = o.Transcriber.EngineDetail },
                meeting = new { detected = signal.Detected, app = signal.App, recording = signal.Recording.ToString(), policy = settings.MeetingPolicy.ToString(), decision = lastMeetingReason, evidence = signal.Evidence },
                mic = new { blocks, silentBlocks, silentBlocksBeforeFirstSignal = silentAtStart, msToFirstSignal = firstSignalMs, gaps, maxGapMs = Math.Round(maxGapMs), deviceChanges, reopens, captureErrors, gainCorrections, lastError },
                retentionDays = ListeningSettings.RetentionDays,
                keepAudio = settings.KeepAudio,
                processCpuPercentRecent = cpuPercent,
                updated = o.Now().ToString("o")
            };
        }
    }

    private void MaybeWriteStatus(bool force)
    {
        var now = o.Now();
        if (!force && now - lastStatusWrite < TimeSpan.FromSeconds(5)) return;
        lastStatusWrite = now;
        try
        {
            var json = JsonSerializer.Serialize(StatusObject(), new JsonSerializerOptions { WriteIndented = true });
            if (json == lastStatusJson) return;
            lastStatusJson = json;
            var temporary = o.StatusPath + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, o.StatusPath, true);
        }
        catch (IOException) { }
    }

    /// <summary>Stops the timer and worker, closes the microphone, clears the queue and deletes temporary audio. Safe to call more than once.</summary>
    public void Dispose()
    {
        Capture? toClose;
        lock (sync) { if (disposed) return; disposed = true; toClose = capture; capture = null; }
        timer?.Dispose();
        shutdown.Cancel();
        try { inflight.Cancel(); } catch { }
        if (toClose != null) CloseCapture(toClose);
        lock (queue) queue.Clear();
        worker?.Join(3000);
        DeleteDirectoryFiles(TempDirectory);
    }
}
