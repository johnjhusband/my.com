// Optional wake-word "vote" using a local keyword spotter and voice-activity gate; both run on-device.

namespace MyDot;

/// <summary>Detects the wake keyword in 16 kHz mono float samples.</summary>
internal interface IKeywordDetector : IDisposable { bool Detect(float[] samples); }
/// <summary>Decides whether 16 kHz mono float samples contain speech.</summary>
internal interface ISpeechGate : IDisposable { bool HasSpeech(float[] samples); }

// Wake-word phase 2. A sherpa-onnx keyword spotter and a Silero VAD must BOTH agree that a live segment contains the wake keyword.
// The vote never creates a request by itself: it only arms the existing WakeTracker so the NEXT live segment (within its
// window) is treated as the request, which rescues wake names the text matcher missed. Off by default.
/// <summary>Combines a keyword detector and a speech gate; a segment gets a positive vote only when both agree.</summary>
internal sealed class WakeVoter : IDisposable
{
    private readonly IKeywordDetector keyword;
    private readonly ISpeechGate gate;

    public WakeVoter(IKeywordDetector keyword, ISpeechGate gate) { this.keyword = keyword; this.gate = gate; }

    /// <summary>Returns true when the 16-bit PCM segment has speech and contains the keyword; any detector error counts as false.</summary>
    public bool Vote(short[] samples)
    {
        if (samples.Length == 0) return false;
        var floats = new float[samples.Length];
        for (var i = 0; i < samples.Length; i++) floats[i] = samples[i] / 32768f;
        try { return gate.HasSpeech(floats) && keyword.Detect(floats); }
        catch { return false; }
    }

    public void Dispose() { keyword.Dispose(); gate.Dispose(); }
}

/// <summary>Locates the keyword-spotter and VAD model files and creates a <see cref="WakeVoter"/> when they are available.</summary>
internal static class WakeVoterFactory
{
    // Default locations under the app data folder; both can be overridden in Listening settings.
    public static string DefaultKeywordFolder(string root) => Path.Combine(root, "data", "speech", "kws");
    public static string DefaultVadPath(string root) => Path.Combine(root, "data", "speech", "kws", "silero_vad.onnx");

    /// <summary>Returns a short reason when the required model files are missing, or null when all are present.</summary>
    public static string? Missing(string root, ListeningSettings settings)
    {
        var folder = string.IsNullOrWhiteSpace(settings.KeywordModelFolder) ? DefaultKeywordFolder(root) : settings.KeywordModelFolder;
        var vad = string.IsNullOrWhiteSpace(settings.VadModelPath) ? DefaultVadPath(root) : settings.VadModelPath;
        if (!Directory.Exists(folder)) return "keyword model folder not found";
        foreach (var part in new[] { "encoder", "decoder", "joiner" })
            if (SherpaKeywordDetector.FindModel(folder, part) == null) return $"keyword model {part} file missing";
        if (!File.Exists(Path.Combine(folder, "tokens.txt"))) return "keyword tokens.txt missing";
        if (!File.Exists(Path.Combine(folder, "keywords.txt"))) return "keywords.txt missing";
        if (!File.Exists(vad)) return "Silero VAD model not found";
        return null;
    }

    // Null when disabled or when the models are not present; failure never affects listening.
    /// <param name="status">"off", "on", or "unavailable: reason".</param>
    public static WakeVoter? TryCreate(string root, ListeningSettings settings, out string status)
    {
        status = "off";
        if (!settings.KeywordSpotter) return null;
        var missing = Missing(root, settings);
        if (missing != null) { status = "unavailable: " + missing; return null; }
        try
        {
            var folder = string.IsNullOrWhiteSpace(settings.KeywordModelFolder) ? DefaultKeywordFolder(root) : settings.KeywordModelFolder;
            var vad = string.IsNullOrWhiteSpace(settings.VadModelPath) ? DefaultVadPath(root) : settings.VadModelPath;
            var voter = new WakeVoter(new SherpaKeywordDetector(folder), new SileroSpeechGate(vad));
            status = "on";
            return voter;
        }
        catch (Exception error) { status = "unavailable: " + error.Message; return null; }
    }
}

/// <summary>sherpa-onnx keyword spotter (CPU, one thread) configured from a model folder; calls are serialized by a lock.</summary>
internal sealed class SherpaKeywordDetector : IKeywordDetector
{
    // Decodes a wav file to float samples (used by the real-model smoke test).
    internal static float[] ReadSamples(string path)
    {
        using var reader = new NAudio.Wave.AudioFileReader(path);
        var result = new List<float>();
        var buffer = new float[4096];
        int count;
        while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i < count; i++) result.Add(buffer[i]);
        return result.ToArray();
    }

    private readonly object sync = new();
    private readonly SherpaOnnx.KeywordSpotter spotter;

    public SherpaKeywordDetector(string folder)
    {
        var config = new SherpaOnnx.KeywordSpotterConfig();
        config.FeatConfig.SampleRate = 16000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = FindModel(folder, "encoder")!;
        config.ModelConfig.Transducer.Decoder = FindModel(folder, "decoder")!;
        config.ModelConfig.Transducer.Joiner = FindModel(folder, "joiner")!;
        config.ModelConfig.Tokens = Path.Combine(folder, "tokens.txt");
        config.ModelConfig.NumThreads = 1;
        config.ModelConfig.Provider = "cpu";
        config.KeywordsFile = Path.Combine(folder, "keywords.txt");
        config.KeywordsScore = 1.0f;
        config.KeywordsThreshold = 0.25f;
        spotter = new SherpaOnnx.KeywordSpotter(config);
    }

    // Prefers the int8 build (smaller, faster) and ignores the mobile duplicates.
    internal static string? FindModel(string folder, string part)
    {
        if (!Directory.Exists(folder)) return null;
        var files = Directory.GetFiles(folder, part + "*.onnx");
        return files.FirstOrDefault(f => f.Contains(".int8.", StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault();
    }

    public bool Detect(float[] samples)
    {
        lock (sync)
        {
            using var stream = spotter.CreateStream();
            stream.AcceptWaveform(16000, samples);
            stream.AcceptWaveform(16000, new float[8000]); // tail padding so the last word is flushed
            stream.InputFinished();
            while (spotter.IsReady(stream))
            {
                spotter.Decode(stream);
                if (!string.IsNullOrEmpty(spotter.GetResult(stream).Keyword)) return true;
            }
            return false;
        }
    }

    public void Dispose() { lock (sync) spotter.Dispose(); }
}

/// <summary>Silero voice-activity gate (CPU, one thread) run through sherpa-onnx; calls are serialized by a lock.</summary>
internal sealed class SileroSpeechGate : ISpeechGate
{
    private readonly object sync = new();
    private readonly SherpaOnnx.VoiceActivityDetector vad;

    public SileroSpeechGate(string modelPath)
    {
        var config = new SherpaOnnx.VadModelConfig();
        config.SileroVad.Model = modelPath;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.25f;
        config.SileroVad.MinSpeechDuration = 0.25f;
        config.SampleRate = 16000;
        config.NumThreads = 1;
        config.Provider = "cpu";
        vad = new SherpaOnnx.VoiceActivityDetector(config, 30);
    }

    public bool HasSpeech(float[] samples)
    {
        lock (sync)
        {
            vad.Reset();
            vad.AcceptWaveform(samples);
            vad.Flush();
            var found = !vad.IsEmpty() || vad.IsSpeechDetected();
            vad.Clear();
            return found;
        }
    }

    public void Dispose() { lock (sync) vad.Dispose(); }
}
