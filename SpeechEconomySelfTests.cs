using System.Text.Json;

namespace MyDot;

// Self-tests for the memory/speech economy features: Whisper idle residency, single-engine opt-in, WER harness, worker limits,
// Copilot session pruning and the per-session memory report. Synthetic data only; no microphone, audio device or models.
internal static class SpeechEconomySelfTests
{
    private static void Expect(bool condition, string message) { if (!condition) throw new Exception("Speech economy: " + message); }

    public static void Run(string testRoot, List<string> tests)
    {
        CheckDefaults(tests);
        CheckResidency(tests);
        CheckWer(tests);
        CheckCompare(tests);
        CheckSpeechTest(tests);
        CheckWorkerLimits(testRoot, tests);
        CheckPrune(tests);
        CheckMemoryReport(tests);
        CheckKeywordModels(testRoot, tests);
    }

    // Real-model smoke test, only when the optional models are present under data\speech\kws. Uses the model's bundled sample clip
    // ("... LIGHT UP ...") and silence; no microphone or audio output.
    private static void CheckKeywordModels(string testRoot, List<string> tests)
    {
        var appRoot = Directory.GetParent(testRoot)?.Parent?.FullName ?? testRoot;
        var kws = WakeVoterFactory.DefaultKeywordFolder(appRoot);
        var model = Directory.Exists(kws) ? Directory.GetDirectories(kws, "sherpa-onnx-kws-*").FirstOrDefault() : null;
        var vad = WakeVoterFactory.DefaultVadPath(appRoot);
        var sample = model == null ? null : Path.Combine(model, "test_wavs", "0.wav");
        if (model == null || sample == null || !File.Exists(sample) || !File.Exists(vad) || SherpaKeywordDetector.FindModel(model, "encoder") == null)
        { tests.Add("Keyword spotter + Silero VAD real-model smoke test SKIPPED (models not installed under data\\speech\\kws)."); return; }
        var temp = Path.Combine(Path.GetTempPath(), "mydot-kws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (var name in new[] { "tokens.txt" }) File.Copy(Path.Combine(model, name), Path.Combine(temp, name));
            foreach (var part in new[] { "encoder", "decoder", "joiner" }) { var f = SherpaKeywordDetector.FindModel(model, part)!; File.Copy(f, Path.Combine(temp, Path.GetFileName(f))); }
            File.Copy(Path.Combine(model, "test_wavs", "test_keywords.txt"), Path.Combine(temp, "keywords.txt"));
            using var detector = new SherpaKeywordDetector(temp);
            using var gate = new SileroSpeechGate(vad);
            var speech = SherpaTranscriber.ReadSamples(sample);
            var silence = new float[16000 * 3];
            Expect(detector.Detect(speech), "the spotter must find 'light up' in the model's sample clip");
            Expect(!detector.Detect(silence), "the spotter must not fire on silence");
            Expect(gate.HasSpeech(speech) && !gate.HasSpeech(silence), "Silero must separate speech from silence");
            tests.Add("Keyword spotter + Silero VAD real-model smoke test: spots a keyword in the model's own sample clip, silent on silence; VAD separates speech from silence.");
        }
        finally { try { Directory.Delete(temp, true); } catch { } }
    }

    private static void CheckDefaults(List<string> tests)
    {
        var s = new ListeningSettings();
        Expect(s.WhisperIdleMinutes == 10 && !s.ParakeetOnly && !s.KeywordSpotter, "new settings defaults");
        Expect(!SingleEngine.Effective(s), "single engine must be off by default");
        Expect(!SingleEngine.Effective(new ListeningSettings { ParakeetOnly = true }), "single engine needs the recording notice acknowledged");
        var speech = new LocalSpeech(Path.Combine(Path.GetTempPath(), "mydot-none-" + Guid.NewGuid().ToString("N")));
        Expect(!speech.Ready && !speech.CanReload, "a fresh LocalSpeech has nothing to reload");
        tests.Add("Speech economy defaults: Whisper idle unload 10 min, Parakeet-only OFF (needs consent), keyword spotter OFF.");
    }

    private static void CheckResidency(List<string> tests)
    {
        var now = DateTimeOffset.Now;
        var since = now.AddMinutes(-11);
        Expect(WhisperResidency.ShouldUnload(ListenState.Private, true, false, 10, since, since, now), "unload after 10 idle minutes in Private");
        Expect(!WhisperResidency.ShouldUnload(ListenState.Private, true, false, 10, now.AddMinutes(-5), now.AddMinutes(-5), now), "not before the idle time");
        Expect(!WhisperResidency.ShouldUnload(ListenState.Listening, true, false, 10, null, since, now), "never unload while Listening");
        Expect(!WhisperResidency.ShouldUnload(ListenState.Dictating, true, false, 10, since, since, now), "never unload while Dictating");
        Expect(!WhisperResidency.ShouldUnload(ListenState.Off, true, true, 10, since, since, now), "never unload while busy");
        Expect(!WhisperResidency.ShouldUnload(ListenState.Off, true, false, 0, since, since, now), "0 minutes means never unload");
        Expect(!WhisperResidency.ShouldUnload(ListenState.Paused, true, false, 10, since, now.AddMinutes(-1), now), "recent use resets the idle clock");
        Expect(WhisperResidency.ShouldReload(ListenState.Listening, false, true, false, false, TimeSpan.Zero), "reload when listening needs Whisper and Parakeet cannot serve");
        Expect(!WhisperResidency.ShouldReload(ListenState.Listening, false, true, true, false, TimeSpan.FromMinutes(1)), "Parakeet ready: no Whisper reload");
        Expect(!WhisperResidency.ShouldReload(ListenState.Listening, false, true, false, true, TimeSpan.FromSeconds(5)), "Parakeet loading gets a grace period");
        Expect(WhisperResidency.ShouldReload(ListenState.Listening, false, true, false, true, TimeSpan.FromSeconds(60)), "grace ends");
        Expect(!WhisperResidency.ShouldReload(ListenState.Private, false, true, false, false, TimeSpan.Zero), "no reload while Private");
        Expect(WhisperResidency.NormalizeMinutes(-3) == 0 && WhisperResidency.NormalizeMinutes(9999) == 240, "minutes are clamped");
        tests.Add("Whisper idle residency policy: unloads only when Private/Off/Paused and idle, never while Listening/Dictating/busy; 0 disables; reload rules with Parakeet grace.");
    }

    private static void CheckWer(List<string> tests)
    {
        Expect(WordErrorRate.Compute("the cat sat", "The cat sat.").Errors == 0, "case and punctuation are ignored");
        var sub = WordErrorRate.Compute("the cat sat on the mat", "the cat sit on the mat");
        Expect(sub.Errors == 1 && sub.Substitutions == 1 && Math.Abs(sub.Rate - 1.0 / 6) < 1e-9, "one substitution");
        var del = WordErrorRate.Compute("one two three four", "one three four");
        Expect(del.Deletions == 1 && del.Errors == 1, "one deletion");
        var ins = WordErrorRate.Compute("one two", "one two three");
        Expect(ins.Insertions == 1 && ins.Errors == 1, "one insertion");
        Expect(WordErrorRate.Compute("hello world", "").Rate == 1, "empty hypothesis is 100% WER");
        Expect(WordErrorRate.Compute("don't stop", "don\u2019t stop").Errors == 0, "curly apostrophes are normalised");
        tests.Add("Word error rate: substitutions, deletions, insertions, case/punctuation/apostrophe normalisation.");
    }

    private static void CheckCompare(List<string> tests)
    {
        var folder = Path.Combine(Path.GetTempPath(), "mydot-compare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "a.wav"), new byte[44]); File.WriteAllText(Path.Combine(folder, "a.txt"), "open the pod bay doors");
            File.WriteAllBytes(Path.Combine(folder, "b.wav"), new byte[44]); File.WriteAllText(Path.Combine(folder, "b.txt"), "what time is it");
            File.WriteAllBytes(Path.Combine(folder, "c.wav"), new byte[44]); // no reference: skipped
            var perfect = new ComparisonEngine("perfect", (wav, _) => Task.FromResult(Path.GetFileNameWithoutExtension(wav) == "a" ? "Open the pod bay doors." : "what time is it"));
            var flawed = new ComparisonEngine("flawed", (wav, _) => Task.FromResult(Path.GetFileNameWithoutExtension(wav) == "a" ? "open the bay doors" : "what time is it"));
            var broken = new ComparisonEngine("broken", (_, _) => throw new InvalidOperationException("no model"));
            var report = SpeechCompare.RunAsync(folder, new[] { perfect, flawed, broken }, default).GetAwaiter().GetResult();
            Expect(report.Clips == 2 && report.Skipped.Count == 1, "clips without a reference are skipped");
            var p = report.Engines[0]; var f = report.Engines[1]; var b = report.Engines[2];
            Expect(p.Errors == 0 && p.Wer == 0, "perfect engine has WER 0");
            Expect(f.Errors == 1 && f.Words == 9 && Math.Abs(f.Wer - Math.Round(1.0 / 9, 4)) < 1e-9, "flawed engine counts its deletion");
            Expect(b.Failed == 2 && b.Wer == 1, "a failing engine scores 100% and is reported as failed");
            var markdown = SpeechCompare.ToMarkdown(report);
            Expect(markdown.Contains("perfect") && markdown.Contains("flawed") && markdown.Contains("Skipped"), "markdown report lists engines and skips");
            using var json = JsonDocument.Parse(SpeechCompare.ToJson(report));
            Expect(json.RootElement.GetProperty("Engines").GetArrayLength() == 3, "json report has every engine");
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
        tests.Add("Speech comparison harness (fake engines, temp folder): per-engine WER, skipped clips without reference text, engine failure counted as 100%, markdown and JSON output.");
    }

    // Guided speech test: sentence file parsing, clip folder layout, and the plain recommendation. No microphone is opened.
    private static void CheckSpeechTest(List<string> tests)
    {
        var parsed = SpeechRecord.ParseSentences(new[] { "# comment", "  Cortana, stop  ", "", "Second one" });
        Expect(parsed.Count == 2 && parsed[0] == "Cortana, stop" && SpeechRecord.ClipName(0) == "001", "sentence parser skips comments and blanks");
        var folder = Path.Combine(Path.GetTempPath(), "mydot-record-" + Guid.NewGuid().ToString("N"));
        try
        {
            SpeechRecord.WriteClip(folder, 2, new byte[32000], "Cortana, what time is it");
            Expect(File.Exists(Path.Combine(folder, "003.wav")) && File.ReadAllText(Path.Combine(folder, "003.txt")) == "Cortana, what time is it", "clip and reference are written together");
            using var reader = new NAudio.Wave.WaveFileReader(Path.Combine(folder, "003.wav"));
            Expect(reader.WaveFormat.SampleRate == 16000 && reader.WaveFormat.Channels == 1 && reader.WaveFormat.BitsPerSample == 16, "clips are 16 kHz mono 16-bit");
            Expect(SpeechCompare.Discover(folder).Count == 1, "the compare harness finds the recorded clip");
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
        ComparisonReport Report(double parakeetErrors, double whisperErrors, int clips = 25)
        {
            EngineReport Engine(string name, int errors) => new(name, clips, 0, errors, 1000, errors / 1000.0, errors, 0, 0, 10, 100,
                Enumerable.Range(0, clips).Select(i => new ClipResult("x.wav", i < 5 ? "Cortana stop" : "hello there", "", i == 10 ? errors : 0, 2, 0, 1, null)).ToList());
            return new ComparisonReport(DateTime.UtcNow, "t", clips, new List<EngineReport> { Engine("Whisper (x)", (int)whisperErrors), Engine("Parakeet", (int)parakeetErrors) }, new List<string>());
        }
        Expect(SpeechCompare.Recommend(Report(5, 5, 10)).StartsWith("Not enough data"), "too few clips gives no verdict");
        Expect(SpeechCompare.Recommend(Report(0, 0)).Contains("single engine"), "equal accuracy recommends Parakeet alone");
        Expect(SpeechCompare.Recommend(Report(50, 5)).Contains("Keep Whisper"), "clearly worse Parakeet keeps Whisper");
        Expect(SpeechCompare.Recommend(Report(16, 5)).Contains("Too close"), "small gap keeps both");
        tests.Add("Guided speech test: sentence parsing, 16 kHz clip layout with matching reference, and the Parakeet versus Whisper recommendation thresholds (no microphone).");
    }
    private static void CheckWorkerLimits(string testRoot, List<string> tests)
    {
        var root = Path.Combine(testRoot, "worker-limits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data"));
        try
        {
            Expect(WorkerSettings.LoadLimits(root) == WorkerSettings.Limits.Defaults, "defaults when the file is absent");
            WorkerSettings.SetAllowAll(root, true);
            var saved = WorkerSettings.SaveLimits(root, 30, 2, 5);
            Expect(saved == new WorkerSettings.Limits(30, 2, 5) && WorkerSettings.LoadLimits(root) == saved, "limits round trip");
            Expect(WorkerSettings.AllowAll(root), "saving limits must keep allowAll");
            var clamped = WorkerSettings.SaveLimits(root, 9999, 99, 99);
            Expect(clamped.IdleMinutes == 240 && clamped.MaxWarm == 6 && clamped.MaxLive == 12, "limits are clamped like the runtime");
            var live = WorkerSettings.SaveLimits(root, 10, 4, 1);
            Expect(live.MaxLive >= live.MaxWarm && live.MaxLive >= 1, "max live is never below max warm");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
        tests.Add("Worker limits settings: defaults, round trip, runtime-compatible clamping, allowAll preserved.");
    }

    private static void CheckPrune(List<string> tests)
    {
        var dir = Path.Combine(Path.GetTempPath(), "mydot-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var now = DateTime.UtcNow;
            string Make(string name, int ageDays, string? lockFile = null)
            {
                var d = Path.Combine(dir, name); Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "events.jsonl"), "{}");
                if (lockFile != null) File.WriteAllText(Path.Combine(d, lockFile), "");
                foreach (var f in Directory.GetFiles(d)) File.SetLastWriteTimeUtc(f, now.AddDays(-ageDays));
                Directory.SetLastWriteTimeUtc(d, now.AddDays(-ageDays));
                return d;
            }
            var old = Make("11111111-1111-1111-1111-111111111111", 60);
            var recent = Make("22222222-2222-2222-2222-222222222222", 2);
            var referenced = Make("33333333-3333-3333-3333-333333333333", 90);
            var running = Make("44444444-4444-4444-4444-444444444444", 90, "inuse.4242.lock");
            var staleLock = Make("55555555-5555-5555-5555-555555555555", 90, "inuse.4343.lock");
            var notSession = Make("scratch", 90);
            var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "33333333-3333-3333-3333-333333333333" };
            bool Alive(int pid) => pid == 4242;
            var plan = SessionPrune.Plan(dir, refs, 30, now, Alive);
            string Decision(string name) => plan.Entries.Single(e => e.Name == name).Decision;
            Expect(Decision("11111111-1111-1111-1111-111111111111") == "remove" && Decision("55555555-5555-5555-5555-555555555555") == "remove", "old unreferenced sessions are candidates");
            Expect(Decision("22222222-2222-2222-2222-222222222222") == "keep" && Decision("33333333-3333-3333-3333-333333333333") == "keep"
                && Decision("44444444-4444-4444-4444-444444444444") == "keep" && Decision("scratch") == "keep", "recent, referenced, in-use and non-session folders are kept");
            Expect(Directory.Exists(old) && Directory.Exists(referenced) && Directory.Exists(running), "planning (dry run) deletes nothing");
            Expect(SessionPrune.Plan(dir, refs, 1, now, Alive).Days == SessionPrune.MinDays, "the age limit has a floor");
            var applied = SessionPrune.Apply(plan, refs, now, Alive);
            Expect(applied.Removed == 2 && !Directory.Exists(old) && !Directory.Exists(staleLock), "apply removes only the candidates");
            Expect(Directory.Exists(recent) && Directory.Exists(referenced) && Directory.Exists(running) && Directory.Exists(notSession), "apply leaves protected sessions alone");
            // A session that becomes referenced between plan and apply is spared.
            var late = Make("66666666-6666-6666-6666-666666666666", 90);
            var plan2 = SessionPrune.Plan(dir, refs, 30, now, Alive);
            refs.Add("66666666-6666-6666-6666-666666666666");
            SessionPrune.Apply(plan2, refs, now, Alive);
            Expect(Directory.Exists(late), "a session referenced after planning must be spared");
            // Ledger discovery reads GUIDs from tasks/continuity files.
            var root = Path.Combine(dir, "root"); Directory.CreateDirectory(Path.Combine(root, "data"));
            File.WriteAllText(Path.Combine(root, "data", "tasks.json"), "[{\"sessionId\":\"77777777-7777-7777-7777-777777777777\"}]");
            File.WriteAllText(Path.Combine(root, "data", "continuity.json"), "{\"supervisorId\":\"88888888-8888-8888-8888-888888888888\"}");
            var ids = SessionPrune.ReferencedSessions(root);
            Expect(ids.Contains("77777777-7777-7777-7777-777777777777") && ids.Contains("88888888-8888-8888-8888-888888888888"), "ledger and supervisor sessions are protected");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        tests.Add("Copilot session prune (temp folder): dry run by default; keeps recent, ledger-referenced, supervisor, in-use and non-session folders; --apply removes only old unreferenced sessions and re-checks before deleting.");
    }

    private static void CheckMemoryReport(List<string> tests)
    {
        var rng = new Random(7);
        var samples = new List<MemorySample>();
        for (var i = 0; i < 60; i++)
        {
            var live = i % 4;
            samples.Add(new MemorySample(DateTimeOffset.Now, 300 + live * 160 + rng.Next(-5, 5), live, 0, live + 1, true));
        }
        var report = MemoryReport.Analyze(samples, 1, 2, 3);
        Expect(report.Buckets.Count == 4 && report.SlopeMbPerSession is { } slope && Math.Abs(slope - 160) < 5, "regression recovers the per-session cost");
        Expect(report.Correlation > 0.99 && report.UnloadEvents == 2 && report.LoadEvents == 3, "correlation and model event counts");
        Expect(MemoryReport.Analyze(samples.Where(s => s.LiveWorkers == 1).ToList(), 1).SlopeMbPerSession == null, "no slope without variation");
        Expect(MemoryReport.ToMarkdown(report).Contains("per additional live session") && MemoryReport.ToMarkdown(MemoryReport.Analyze(new List<MemorySample>(), 1)).Contains("No samples"), "markdown output");
        var dir = Path.Combine(Path.GetTempPath(), "mydot-memrep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var day = DateTime.Now.ToString("yyyy-MM-dd");
            File.WriteAllLines(Path.Combine(dir, day + ".jsonl"), new[]
            {
                $"{{\"t\":\"{DateTimeOffset.Now:o}\",\"kind\":\"sample\",\"copilotRuntimeMB\":450.5,\"liveWorkers\":2,\"warmWorkers\":1,\"copilotRuntimeCount\":3,\"whisperLoaded\":true}}",
                "{\"kind\":\"model-unload\",\"model\":\"whisper\"}", "not json", "{\"kind\":\"sample\"}"
            });
            var read = MemoryReport.ReadSamples(dir, 1);
            Expect(read.Count == 1 && read[0].LiveWorkers == 2 && read[0].CopilotMb == 450.5, "telemetry samples are parsed, bad lines skipped");
            Expect(MemoryReport.CountModelEvents(dir).Unloads == 1, "model events are counted");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        tests.Add("Per-session memory report (synthetic telemetry): least-squares MB per live session, buckets, model unload/load counts, tolerant parsing.");
    }
}
