using NAudio.Wave;

namespace MyDot;

// Offline Parakeet-TDT recogniser through the sherpa-onnx C# API (CPU, int8, hotword-biased modified beam search).
internal sealed class SherpaTranscriber : IListenTranscriber, IDisposable
{
    public enum LoadState { NotStarted, Downloading, Loading, Ready, Failed }

    private readonly string root;
    private readonly object gate = new();
    private SherpaOnnx.OfflineRecognizer? recognizer;
    private volatile LoadState state = LoadState.NotStarted;
    private Task? loading;
    private int consecutiveFailures;

    public SherpaTranscriber(string root) { this.root = root; }

    public bool Ready => state == LoadState.Ready;
    public LoadState State => state;
    public string Detail { get; private set; } = "not started";
    public double LastDecodeMs { get; private set; }
    public double LastAudioSeconds { get; private set; }

    // Starts the download/load once, in the background. Failure leaves State == Failed so callers fall back to Whisper.
    public Task EnsureLoadedAsync(Action<string>? progress = null, CancellationToken token = default)
    {
        lock (gate)
        {
            if (loading is { IsCompleted: false } || state is LoadState.Ready) return loading ?? Task.CompletedTask;
            if (state == LoadState.Failed) return Task.CompletedTask;
            loading = Task.Run(async () =>
            {
                try
                {
                    void Report(string text) { Detail = text; progress?.Invoke(text); }
                    if (!SherpaModel.IsInstalled(root)) { state = LoadState.Downloading; await SherpaModel.EnsureAsync(root, Report, token); }
                    else SherpaModel.WriteSupportFiles(root);
                    state = LoadState.Loading;
                    Report("Loading the Parakeet speech model...");
                    var created = new SherpaOnnx.OfflineRecognizer(BuildConfig(root));
                    lock (gate) { recognizer = created; consecutiveFailures = 0; }
                    state = LoadState.Ready;
                    Report("Parakeet speech model ready.");
                }
                catch (Exception error)
                {
                    state = LoadState.Failed;
                    Detail = "Parakeet could not load; using Whisper. " + error.Message;
                }
            }, CancellationToken.None);
            return loading;
        }
    }

    // Test hook and settings reset: allows another attempt after a failure.
    public void ResetFailure() { lock (gate) { if (state == LoadState.Failed) { state = LoadState.NotStarted; Detail = "retrying"; loading = null; } } }

    internal static SherpaOnnx.OfflineRecognizerConfig BuildConfig(string root)
    {
        var dir = SherpaModel.ModelDirectory(root);
        var config = new SherpaOnnx.OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.int8.onnx");
        config.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.int8.onnx");
        config.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.int8.onnx");
        config.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.ModelingUnit = "bpe";
        config.ModelConfig.BpeVocab = SherpaModel.BpeVocabPath(root);
        config.DecodingMethod = "modified_beam_search";
        config.HotwordsFile = SherpaModel.HotwordsPath(root);
        config.HotwordsScore = 2.0f;
        return config;
    }

    public string Transcribe(string wavPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var samples = ReadSamples(wavPath);
        return Decode(samples, token);
    }

    public string Decode(float[] samples, CancellationToken token)
    {
        SherpaOnnx.OfflineRecognizer engine;
        lock (gate) engine = recognizer ?? throw new InvalidOperationException("Parakeet is not loaded.");
        if (samples.Length == 0 || !samples.Any(s => Math.Abs(s) > 0.0001f)) return "";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                using var stream = engine.CreateStream();
                stream.AcceptWaveform(16000, samples);
                engine.Decode(stream);
                var text = stream.Result.Text ?? "";
                LastDecodeMs = clock.Elapsed.TotalMilliseconds;
                LastAudioSeconds = samples.Length / 16000.0;
                consecutiveFailures = 0;
                return text.Trim();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            lock (gate) { if (++consecutiveFailures >= 3) { state = LoadState.Failed; Detail = "Parakeet failed repeatedly; using Whisper."; } }
            throw;
        }
    }

    internal static float[] ReadSamples(string path)
    {
        using var reader = new AudioFileReader(path);
        var result = new List<float>((int)Math.Min(reader.Length / 4 + 1, 16000 * 60));
        var buffer = new float[4096];
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < count; i++) result.Add(buffer[i]);
        return result.ToArray();
    }

    public void Dispose()
    {
        lock (gate) { recognizer?.Dispose(); recognizer = null; if (state == LoadState.Ready) state = LoadState.NotStarted; }
    }
}

// Chooses the live engine per segment. "auto" (default) = Parakeet once loaded, Whisper otherwise or after any failure; "whisper" = Whisper only.
internal sealed class ListeningEngineTranscriber(IListenTranscriber whisper, SherpaTranscriber? sherpa, Func<string> setting) : IListenTranscriber
{
    public const string Auto = "auto", WhisperOnly = "whisper";
    public string LastEngine { get; private set; } = "whisper";

    public static string Normalize(string? value) => string.Equals(value, WhisperOnly, StringComparison.OrdinalIgnoreCase) ? WhisperOnly : Auto;

    private bool UseSherpa => sherpa is { Ready: true } && Normalize(setting()) == Auto;

    public bool Ready => UseSherpa || whisper.Ready;
    public string Engine => UseSherpa ? "parakeet" : "whisper";
    public string EngineDetail => sherpa == null ? "whisper only" : $"{Normalize(setting())}; parakeet {sherpa.State}: {sherpa.Detail}";

    public string Transcribe(string wavPath, CancellationToken token)
    {
        if (UseSherpa)
        {
            try { LastEngine = "parakeet"; return sherpa!.Transcribe(wavPath, token); }
            catch (OperationCanceledException) { throw; }
            catch { /* segment falls back to Whisper below */ }
        }
        LastEngine = "whisper";
        if (!whisper.Ready) throw new InvalidOperationException("No speech engine is ready.");
        return whisper.Transcribe(wavPath, token);
    }
}
