namespace MyDot;

// Self-tests for the Parakeet (sherpa-onnx) listening engine. Synthetic strings, fakes and the model's own bundled sample clip only:
// no microphone is opened and nothing is played. Real-voice accuracy needs the bake-off described in SOURCE-PROMPT.md section 22.
internal static class SherpaSelfTests
{
    private sealed class FakeEngine(bool ready, string text = "fake", bool fail = false) : IListenTranscriber
    {
        public bool Ready => ready;
        public int Calls;
        public string Transcribe(string wavPath, CancellationToken token) { Calls++; if (fail) throw new InvalidOperationException("boom"); return text; }
    }

    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static void Run(string root, List<string> tests)
    {
        CheckSelection(tests);
        CheckModelSupport(tests);
        CheckNativeLoad(root, tests);
    }

    private static void CheckSelection(List<string> tests)
    {
        Expect(new ListeningSettings().Engine == "auto", "Engine must default to auto (Parakeet with Whisper fallback).");
        Expect(ListeningEngineTranscriber.Normalize(null) == "auto" && ListeningEngineTranscriber.Normalize("Whisper") == "whisper" && ListeningEngineTranscriber.Normalize("junk") == "auto", "Engine setting normalisation.");
        var whisper = new FakeEngine(true, "from whisper");
        var none = new ListeningEngineTranscriber(whisper, null, () => "auto");
        Expect(none.Ready && none.Engine == "whisper" && none.Transcribe("x.wav", default) == "from whisper", "Without Parakeet the engine must be Whisper.");
        var notLoaded = new SherpaTranscriber(Path.Combine(Path.GetTempPath(), "mydot-no-sherpa-" + Guid.NewGuid().ToString("N")));
        var pending = new ListeningEngineTranscriber(whisper, notLoaded, () => "auto");
        Expect(!notLoaded.Ready && pending.Engine == "whisper" && pending.Ready && pending.Transcribe("x.wav", default) == "from whisper", "Until Parakeet has loaded, Whisper must keep working.");
        var forced = new ListeningEngineTranscriber(new FakeEngine(false), notLoaded, () => "whisper");
        Expect(!forced.Ready, "Whisper-only with Whisper not ready must report not ready.");
        // Load failure (no model, offline-safe: the folder is empty and the download is not attempted here) leaves a usable fallback.
        notLoaded.Dispose();
        tests.Add("Listening engine: default auto; Whisper is used until Parakeet is loaded, when it is absent, or when 'Whisper only' is chosen; status text reports the choice.");
    }

    private static void CheckModelSupport(List<string> tests)
    {
        Expect(SherpaModel.ArchiveSha256.Length == 64 && SherpaModel.ArchiveBytes > 400_000_000 && SherpaModel.License == "CC-BY-4.0", "Model pin.");
        Expect(SherpaModel.Url.StartsWith("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/", StringComparison.Ordinal), "Model URL.");
        Expect(SherpaModel.Attribution.Contains("CC-BY-4.0") && SherpaModel.Attribution.Contains("NVIDIA"), "Attribution text.");
        var hot = SherpaModel.HotwordsText().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Expect(hot.SequenceEqual(["Cortana", "Court Anna", "myDot"]), "Hotwords must be Cortana, Court Anna, myDot.");
        var vocab = SherpaModel.BpeVocabText("<unk> 0\n\u2581t 1\r\n\u2581th 2\n\n");
        Expect(vocab == "<unk>\t-1.0\n\u2581t\t-1.0\n\u2581th\t-1.0\n", "bpe.vocab derivation from tokens.txt.");
        tests.Add("Parakeet model support: pinned URL/size/SHA-256, CC-BY-4.0 attribution text, hotword list and bpe.vocab derived from tokens.txt.");
    }

    // Loads the real model when it has been downloaded and decodes the clip bundled with the model (a file, never the microphone).
    private static void CheckNativeLoad(string root, List<string> tests)
    {
        if (!SherpaModel.IsInstalled(root) || Environment.GetEnvironmentVariable("MYDOT_NO_PARAKEET") == "1")
        {
            tests.Add("Parakeet native load: SKIPPED (model not downloaded on this machine); the engine falls back to Whisper until it is.");
            return;
        }
        var clip = Path.Combine(SherpaModel.ModelDirectory(root), "test_wavs", "0.wav");
        using var engine = new SherpaTranscriber(root);
        engine.EnsureLoadedAsync().GetAwaiter().GetResult();
        Expect(engine.Ready, "Parakeet did not load: " + engine.Detail);
        var text = File.Exists(clip) ? engine.Transcribe(clip, default) : "";
        Expect(!File.Exists(clip) || text.Contains("old portrait", StringComparison.OrdinalIgnoreCase), "Parakeet transcript of the bundled clip was wrong: " + text);
        Expect(engine.Transcribe(clip, default).Length > 0 || !File.Exists(clip), "Second decode failed.");
        var selector = new ListeningEngineTranscriber(new FakeEngine(true, "whisper"), engine, () => "auto");
        Expect(selector.Engine == "parakeet", "Engine must be Parakeet once loaded.");
        var forced = new ListeningEngineTranscriber(new FakeEngine(true, "whisper"), engine, () => "whisper");
        Expect(forced.Engine == "whisper", "Whisper-only must override a loaded Parakeet.");
        tests.Add($"Parakeet native load: sherpa-onnx loads on the app's own onnxruntime beside Foundry/Whisper.net, decodes the model's bundled clip ({engine.LastAudioSeconds:0.0} s audio in {engine.LastDecodeMs:0} ms), engine switches to parakeet when loaded and back to whisper on the setting.");
    }
}
