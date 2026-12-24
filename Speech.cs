using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging.Abstractions;
using NAudio.Wave;
using System.Text;
using Whisper.net;

namespace MyDot;

internal sealed class AudioRecorder : IDisposable
{
    private readonly object gate = new();
    private IMicrophoneEndpoint? endpoint;
    private WaveFileWriter? writer;
    private MemoryStream? buffer;
    private TaskCompletionSource? stopped;
    private bool stopRequested;
    private bool closing;
    private float signalLevel;
    private readonly Func<IMicrophoneEndpoint> createEndpoint;
    public event Action<Exception?>? UnexpectedStop;
    public bool IsOpen { get { lock (gate) return endpoint != null || closing; } }
    public string? DeviceName { get { lock (gate) return endpoint?.Name; } }
    public float SignalLevel { get { lock (gate) return signalLevel; } }
    public int GainCorrections { get; private set; }
    public AudioRecorder(Func<IMicrophoneEndpoint>? createEndpoint = null)
    {
        this.createEndpoint = createEndpoint ?? (() => new MicrophoneEndpoint());
    }

    public void Start()
    {
        var starting = false;
        try
        {
            lock (gate)
            {
                if (endpoint != null || closing) throw new InvalidOperationException("The microphone is already open or still closing.");
                starting = true;
                buffer = new MemoryStream();
                var session = endpoint = createEndpoint();
                var input = session.Input;
                GainCorrections = 0;
                MaintainInputLevel(force: true);
                writer = new WaveFileWriter(buffer, input.WaveFormat);
                var completion = stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
                stopRequested = false;
                input.DataAvailable += (_, e) =>
                {
                    lock (gate)
                    {
                        if (endpoint != session || writer == null) return;
                        writer.Write(e.Buffer, 0, e.BytesRecorded);
                        var peak = 0f;
                        for (var index = 0; index + 1 < e.BytesRecorded; index += 2)
                            peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(e.Buffer, index) / 32768f));
                        signalLevel = peak;
                    }
                };
                input.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) completion.TrySetException(e.Exception);
                    else completion.TrySetResult();
                    bool unexpected;
                    lock (gate) unexpected = endpoint == session && !stopRequested;
                    if (unexpected) UnexpectedStop?.Invoke(e.Exception);
                };
                input.StartRecording();
                MaintainInputLevel();
            }
        }
        catch { if (starting) CloseCore(); throw; }
    }

    public void MaintainInputLevel(bool force = false)
    {
        lock (gate)
        {
            if (endpoint == null || closing) return;
            if (endpoint.Muted) throw new IOException("The Windows microphone is muted. Unmute it before listening.");
            var level = endpoint.Level;
            if (!force && level >= 0.999f) return;
            endpoint.Level = 1f;
            if (!(endpoint.Level >= 0.999f))
                throw new IOException("Windows did not keep the microphone input level at 100%. Recording was stopped.");
            if (!force) GainCorrections++;
        }
    }

    public async Task<byte[]> StopAsync()
    {
        Task completion;
        IWaveIn input;
        lock (gate)
        {
            if (endpoint == null) return [];
            input = endpoint.Input;
            completion = stopped!.Task;
            stopRequested = true;
        }
        try
        {
            input.StopRecording();
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch { CloseCore(); throw; }
        return CloseCore(retainAudio: true);
    }

    private byte[] CloseCore(bool retainAudio = false)
    {
        IMicrophoneEndpoint? previous;
        WaveFileWriter? previousWriter;
        MemoryStream? previousBuffer;
        lock (gate)
        {
            if (closing) return [];
            closing = true;
            stopRequested = true;
            previous = endpoint; endpoint = null;
            previousWriter = writer; writer = null;
            previousBuffer = buffer; buffer = null;
            signalLevel = 0;
            stopped?.TrySetResult();
        }
        try
        {
            // WASAPI disposal joins its capture thread; never hold the data callback's lock here.
            try { previous?.Dispose(); }
            finally { previousWriter?.Dispose(); }
            return retainAudio ? previousBuffer?.ToArray() ?? [] : [];
        }
        finally
        {
            previousBuffer?.Dispose();
            lock (gate) closing = false;
        }
    }
    public void Dispose() => CloseCore();
}

internal sealed class LocalSpeech : IAsyncDisposable
{
    private readonly string root;
    private readonly SemaphoreSlim gate = new(1, 1);
    private IModel? model;
    private WhisperFactory? factory;
    private WhisperProcessor? processor;
    private SpeechProfile? activeProfile;
    private bool managerCreated;
    private SpeechProfile? reloadProfile;
    private long lastUsedTicks = DateTime.UtcNow.Ticks;
    public bool Ready => activeProfile != null;
    public SpeechProfile? ActiveProfile => activeProfile;
    // True when the model is not in memory but will be loaded on demand (after an idle unload, or deferred at startup).
    public bool CanReload => activeProfile == null && reloadProfile != null;
    public DateTime LastUsedUtc => new(Interlocked.Read(ref lastUsedTicks), DateTimeKind.Utc);
    public LocalSpeech(string root) { this.root = root; }

    private void Touch() => Interlocked.Exchange(ref lastUsedTicks, DateTime.UtcNow.Ticks);

    // Remembers the profile to load later without loading it now (single-engine mode keeps Whisper out of memory until needed).
    public void Defer(SpeechProfile profile) { if (activeProfile == null) reloadProfile = profile; }

    // Loads the remembered profile if the model is not in memory. Safe to call repeatedly and from several callers.
    public async Task EnsureLoadedAsync(Action<string> progress, CancellationToken token)
    {
        if (Ready) return;
        var profile = reloadProfile;
        if (profile == null) throw new InvalidOperationException("Local speech is not ready.");
        await InitializeAsync(progress, token, profile);
    }

    // Idle unload: frees the model but remembers it, so the next use reloads it. Waits for an in-flight transcription.
    public async Task<bool> UnloadForIdleAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (activeProfile == null) return false;
            reloadProfile = activeProfile;
            await UnloadAsync();
            return true;
        }
        finally { gate.Release(); }
    }

    public async Task InitializeAsync(Action<string> progress, CancellationToken token, SpeechProfile? profile = null)
    {
        await gate.WaitAsync(token);
        try
        {
            profile = SpeechProfiles.Get((profile ?? SpeechProfiles.Load(root)).Id);
            if (activeProfile?.Id == profile.Id) { Touch(); return; }
            await UnloadAsync();
            Touch();
            if (!profile.IsFoundry)
            {
                var path = await SpeechProfiles.EnsureModelAsync(root, profile, progress, token);
                progress($"Loading {profile.Label} on CPU...");
                factory = WhisperFactory.FromPath(path);
                processor = factory.CreateBuilder()
                    .WithLanguage("en")
                    .WithNoContext()
                    .WithPrompt(WakeWord.VocabularyPrompt)
                    .WithCarryInitialPrompt(true)
                    .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 8))
                    .Build();
                token.ThrowIfCancellationRequested();
                activeProfile = profile; reloadProfile = null;
                progress($"{profile.Label} ready. Dictation mic closed.");
                return;
            }
            var directory = Path.Combine(root, "data", "speech");
            Directory.CreateDirectory(directory);
            progress("Preparing local speech model...");
            if (!managerCreated)
            {
                await FoundryLocalManager.CreateAsync(new Configuration
                {
                    AppName = "myDot",
                    AppDataDir = directory,
                    ModelCacheDir = Path.Combine(directory, "models"),
                    LogsDir = Path.Combine(directory, "logs"),
                    DisableNonessentialTelemetry = true
                }, NullLogger.Instance, token);
                managerCreated = true;
            }
            var manager = FoundryLocalManager.Instance;
            var catalog = await manager.GetCatalogAsync(token);
            var candidate = await catalog.GetModelAsync(profile.Model, token)
                ?? throw new InvalidOperationException($"The Foundry Local catalog has no {profile.Model} model.");
            model = candidate;
            var last = -1;
            await candidate.DownloadAsync(value =>
            {
                var percent = (int)value;
                if (percent / 10 == last / 10 && last >= 0) return;
                last = percent;
                progress($"Downloading local speech model: {percent}%");
            }, token);
            progress($"Loading {profile.Label}...");
            await candidate.LoadAsync(token);
            token.ThrowIfCancellationRequested();
            activeProfile = profile; reloadProfile = null;
            progress($"{profile.Label} ready. Dictation mic closed.");
        }
        catch { await UnloadAsync(); throw; }
        finally { gate.Release(); }
    }

    private bool promptRejected;

    public async Task<string> TranscribeAsync(string path, CancellationToken token, string? hint = null)
    {
        // After an idle unload the model is brought back here, so a recording made meanwhile is transcribed once it has loaded.
        if (!Ready && CanReload) await EnsureLoadedAsync(_ => { }, token);
        await gate.WaitAsync(token);
        try
        {
            if (!Ready) throw new InvalidOperationException("Local speech is not ready.");
            Touch();
            token.ThrowIfCancellationRequested();
            if (!HasSignal(path)) return "";
            if (processor != null)
            {
                await using var audio = File.OpenRead(path);
                var transcript = new StringBuilder();
                await foreach (var segment in processor.ProcessAsync(audio, token))
                    transcript.Append(segment.Text).Append(' ');
                token.ThrowIfCancellationRequested();
                return transcript.ToString().Trim();
            }
            // The vocabulary hint is best-effort: if the runtime rejects it, remember and retry without.
            // Long recordings are split at silence because Foundry's Whisper only transcribes the first ~30 s.
            return await DictationChunker.TranscribeAsync(path, async part =>
            {
                if (!string.IsNullOrEmpty(hint) && !promptRejected)
                {
                    try { return await RunFoundryAsync(part, hint, token); }
                    catch (Exception error) when (error is not OperationCanceledException && !token.IsCancellationRequested) { promptRejected = true; }
                }
                return await RunFoundryAsync(part, null, token);
            }, token);
        }
        finally { gate.Release(); }
    }

    private async Task<string> RunFoundryAsync(string path, string? hint, CancellationToken token)
    {
        using var session = new AudioSession(model!);
        var options = new Dictionary<string, string> { ["language"] = "en" };
        if (!string.IsNullOrEmpty(hint)) options["prompt"] = hint;
        session.SetOptions(new RequestOptions { AdditionalOptions = options });
        session.SetStreaming(true);
        using var request = new Request();
        request.AddItem(new AudioItem(path));
        await using var response = session.ProcessStreamingRequestAsync(request, token);
        var text = new StringBuilder();
        await foreach (var item in response.WithCancellation(token))
        {
            using (item)
            {
                if (item is SpeechSegmentItem segment) text.Append(segment.Text);
            }
        }
        using var final = await response.FinalResponse;
        return text.ToString().Trim();
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { await UnloadAsync(); }
        finally { gate.Release(); }
    }

    private async Task UnloadAsync()
    {
        activeProfile = null;
        if (processor != null) { await processor.DisposeAsync(); processor = null; }
        factory?.Dispose();
        factory = null;
        if (model != null) { await model.UnloadAsync(); model = null; }
    }

    internal static bool HasSignal(string path)
    {
        using var audio = new AudioFileReader(path);
        var samples = new float[4096];
        int count;
        while ((count = audio.Read(samples, 0, samples.Length)) != 0)
            for (var index = 0; index < count; index++)
                if (Math.Abs(samples[index]) > 0.0001f) return true;
        return false;
    }
}
