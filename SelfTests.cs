using System.Text.Json;
using System.Security.Cryptography;
using NAudio.Wave;

namespace MyDot;

internal static class SelfTests
{
    private static string RealRoot = "";

    public static int Run(string root)
    {
        RealRoot = root;
        var tests = new List<string>();
        try
        {
            using var recorder = new AudioRecorder();
            if (recorder.IsOpen) throw new Exception("Constructing a recorder opened the microphone.");
            if (recorder.StopAsync().GetAwaiter().GetResult().Length != 0) throw new Exception("Stopping an idle recorder returned audio.");
            if (recorder.IsOpen) throw new Exception("Idle stop opened the microphone.");
            tests.Add("No microphone on construction or idle stop.");
            recorder.Dispose();
            recorder.Dispose();
            if (recorder.IsOpen) throw new Exception("Disposed recorder retained its microphone.");
            tests.Add("Disposal is idempotent and microphone remains closed.");
            var created = new List<FakeInput>();
            using (var controlled = new AudioRecorder(() =>
            {
                var input = new FakeInput();
                created.Add(input);
                return new FakeEndpoint(input);
            }))
            {
                if (created.Count != 0) throw new Exception("Idle recorder constructed a capture device.");
                controlled.Start();
                if (!controlled.IsOpen || !created[0].Running) throw new Exception("First toggle did not start capture.");
                try { controlled.Start(); throw new Exception("Duplicate capture was accepted."); }
                catch (InvalidOperationException) { }
                var audio = controlled.StopAsync().GetAwaiter().GetResult();
                if (controlled.IsOpen || created[0].Running || !created[0].Disposed || audio.Length < 44)
                    throw new Exception("Second toggle did not dispose capture and finalize WAV before returning.");
                if (audio[0] != 'R' || audio[1] != 'I') throw new Exception("Captured audio has no WAV signature.");
                controlled.Start();
                controlled.Dispose();
                if (controlled.IsOpen || !created[1].Disposed) throw new Exception("Exit did not release an active capture device.");
            }
            tests.Add("Explicit capture start/stop, duplicate prevention, WAV finalization and active disposal (fake device; no live recording).");
            var faultInput = new FakeInput();
            using (var controlled = new AudioRecorder(() => new FakeEndpoint(faultInput)))
            {
                var signalled = false;
                controlled.UnexpectedStop += _ => signalled = true;
                controlled.Start();
                faultInput.Fail();
                try { controlled.StopAsync().GetAwaiter().GetResult(); throw new Exception("Capture error was ignored."); }
                catch (IOException) { }
                if (!signalled || controlled.IsOpen || !faultInput.Disposed) throw new Exception("Capture error retained a microphone handle.");
            }
            tests.Add("Capture failure is signalled and closes/disposes the device.");
            CheckGain(tests);
            CheckActivation(tests);
            var testRoot = Path.Combine(root, "data", $"speech-settings-test-{Guid.NewGuid():N}");
            var settingsPath = Path.Combine(testRoot, "data", "speech-settings.json");
            var audioPath = Path.Combine(testRoot, "silence.wav");
            try
            {
                SpeechProfiles.Save(testRoot, SpeechProfiles.Get("whisper-medium-en"));
                if (SpeechProfiles.Load(testRoot).Id != "whisper-medium-en")
                    throw new Exception("Speech selection did not persist.");
                File.WriteAllText(settingsPath, "{\"profile\":\"removed-option\"}");
                if (SpeechProfiles.Load(testRoot).Id != SpeechProfiles.DefaultId)
                    throw new Exception("Unavailable saved profile did not fall back.");
                File.WriteAllText(settingsPath, "{broken");
                if (SpeechProfiles.Load(testRoot).Id != SpeechProfiles.DefaultId)
                    throw new Exception("Corrupt speech settings prevented startup.");
                using (var output = new WaveFileWriter(audioPath, new WaveFormat(16000, 16, 1)))
                    output.Write(new byte[32000], 0, 32000);
                if (LocalSpeech.HasSignal(audioPath)) throw new Exception("Digital silence was treated as speech input.");
                using (var output = new WaveFileWriter(audioPath, new WaveFormat(16000, 16, 1)))
                    output.WriteSamples(new float[] { 0, 0.1f, 0, -0.1f }, 0, 4);
                if (!LocalSpeech.HasSignal(audioPath)) throw new Exception("Non-silent audio was discarded.");
                tests.Add("Speech selection persists; invalid settings recover; digital silence is rejected without opening a microphone.");
                CheckWindow(testRoot, tests);
                CheckContinuity(testRoot, tests);
                CheckConversationView(tests);
                CheckIncrementalView(tests);
                CheckSpeechPipeline(tests);
                CheckSpokenLists(tests);
                CheckNoWordsDropped(tests);
                CheckMemoryResidency(tests);
                CheckGreeting(tests);
                CheckUpdateValidation(testRoot, tests);
                CheckUpdateSafety(tests);
                CheckClipboardImages(tests);
                CheckComposer(testRoot, tests);
                TelemetrySelfTests.Run(testRoot, tests);
                EditionSelfTests.Run(testRoot, tests);
                CheckVoice(testRoot, tests);
                ListeningSelfTests.Run(testRoot, tests);
                SpeechEconomySelfTests.Run(testRoot, tests);
                SherpaSelfTests.Run(root, tests);
                ScreenSelfTests.Run(testRoot, tests);
            }
            finally
            {
                if (File.Exists(settingsPath)) File.Delete(settingsPath);
                if (File.Exists(audioPath)) File.Delete(audioPath);
                var windowPath = Path.Combine(testRoot, "data", "window-settings.json");
                if (File.Exists(windowPath)) File.Delete(windowPath);
                VoiceTrace.Root = null;
                foreach (var file in new[] { "conversation.json", "composer.json", "voice-settings.json", "voice-trace.jsonl" })
                {
                    var path = Path.Combine(testRoot, "data", file);
                    if (File.Exists(path)) File.Delete(path);
                }
                var dataDirectory = Path.Combine(testRoot, "data");
                if (Directory.Exists(dataDirectory)) Directory.Delete(dataDirectory);
                if (Directory.Exists(testRoot)) Directory.Delete(testRoot);
            }
            var signature = File.ReadAllBytes(Environment.ProcessPath!);
            if (signature.Length < 2 || signature[0] != 'M' || signature[1] != 'Z') throw new Exception("Executable has no PE signature.");
            tests.Add("Published executable has the Windows PE signature.");
            File.WriteAllText(Path.Combine(root, "data", "self-test.json"), JsonSerializer.Serialize(new { passed = true, microphoneOpened = false, tests }));
            return 0;
        }
        catch (Exception e)
        {
            File.WriteAllText(Path.Combine(root, "data", "self-test.json"), JsonSerializer.Serialize(new { passed = false, error = e.ToString(), tests }));
            return 1;
        }
    }

    private static void CheckVoice(string root, List<string> tests)
    {
        static void Expect(bool ok, string what) { if (!ok) throw new Exception("Voice text: " + what); }
        var reply = VoiceText.Clean("**COPILOT:** Done. See [the docs](https://example.com/x?token=abc) and C:\\Users\\example\\myDot\\Voice.cs.\n> quoted note\n```\nsecret code\n```\n| a | b |\n|---|---|\n| 1 | 2 |");
        Expect(!reply.Contains("COPILOT") && !reply.Contains("**") && !reply.Contains("http") && !reply.Contains("C:\\") && !reply.Contains('>') && !reply.Contains('|') && !reply.Contains("secret code"), $"markdown not stripped: {reply}");
        Expect(reply.Contains("the docs") && reply.Contains("Voice dot cs") && reply.Contains("quoted note") && reply.EndsWith("The code and the table are on screen."), $"content or code/table note wrong: {reply}");
        var secret = VoiceText.Clean("Key is ghp_abcdefghijklmnopqrstuvwxyz0123456789 and password=hunter2 ok");
        Expect(!secret.Contains("ghp_") && !secret.Contains("hunter2") && secret.Contains("a secret value") && !secret.Contains("screen"), $"secret was spoken: {secret}");
        var list = VoiceText.Clean("Results:\n- one\n- two\n- three\n- four\n- five");
        Expect(list.Contains("three.") && list.Contains("five.") && !list.Contains("list of") && !list.Contains("screen"), $"list items not spoken in full: {list}");
        var longText = VoiceText.Clean(string.Join(" ", Enumerable.Repeat("This is a sentence.", 60)));
        Expect(longText.Split("This is a sentence.").Length - 1 == 60 && !longText.Contains("screen"), "long text was shortened");
        var chunks = VoiceText.Chunks(longText);
        Expect(chunks.Count > 1 && chunks[0].Length <= VoiceText.FirstChunkChars && chunks.All(c => c.Length <= VoiceText.LaterChunkChars && c.EndsWith('.')) && string.Join(" ", chunks) == longText.Replace("\n", " "), "chunks lose or cut text");
        var onlyLong = VoiceText.Chunks(string.Join(", ", Enumerable.Repeat("word", 400)) + ".");
        Expect(onlyLong.All(c => c.Length <= VoiceText.LaterChunkChars) && string.Join(" ", onlyLong).Replace(", ", " ").Replace(",", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 400, "one huge sentence lost words");
        Expect(VoiceText.Clean("```\ncode only\n```") == "The code is on screen." && VoiceText.Clean("  ") == "", "code-only reply should say so briefly");
        Expect(VoiceText.Clean("Edited /usr/local/app.log today.").Contains("app dot log"), "unix path not shortened");
        // The 13:09 reply John heard cut off: quoted, bold labels, bullets, a trailing paragraph.
        var real = VoiceText.Clean("> **COPILOT:** **Here is the plain version.**\n>\n> **What works now:**\n> - **Listening:** I'm listening and writing notes.\n> - **Greeting:** I say hello when I start up.\n>\n> **What's on its way:**\n> - **Better ears:** a worker is building a much better engine.\n>\n> **Not tested yet:** none of this has been tried with your real voice.");
        Expect(!real.Contains("COPILOT") && !real.Contains('>') && !real.Contains('*') && real.Contains("Greeting: I say hello") && real.Contains("Better ears: a worker") && real.EndsWith("real voice.") && !real.Contains("screen"), $"structured reply not spoken in full: {real}");
        var numbers = VoiceText.Clean("Release v0.14.2 is 50% done, build 9f3c2ab and id 94658550-1625-4a8d-b15b-f55636e233ee, see https://example.com/a.");
        Expect(numbers.Contains("version 0.14.2") && numbers.Contains("50 percent") && numbers.Contains("an ID") && !numbers.Contains("9f3c2ab") && numbers.Contains("a link"), $"numbers or ids not made speakable: {numbers}");
        var voices = new List<VoiceChoice>
        {
            new("1", "Microsoft Zira", "en-US", false), new("2", "Microsoft Mark", "en-US", true),
            new("3", "Microsoft David", "en-US", true), new("4", "Microsoft Hedda", "de-DE", false)
        };
        Expect(VoicePicker.Choose(voices, null)?.Id == "3", "default voice should be David");
        voices.Add(new("5", "Microsoft Guy Online (Natural)", "en-US", true));
        Expect(VoicePicker.Choose(voices, null)?.Id == "5" && VoicePicker.Choose(voices, "1")?.Id == "1" && VoicePicker.Choose(new List<VoiceChoice>(), null) == null, "voice selection wrong");
        var settings = VoiceSettings.Load(root);
        Expect(settings.Enabled && settings.Speed > 0.5 && settings.Volume > 0, "defaults wrong");
        settings.Enabled = false; settings.Speed = 1.2; settings.Save(root);
        var saved = VoiceSettings.Load(root);
        var path = Path.Combine(root, "data", "voice-settings.json");
        File.WriteAllText(path, "{broken");
        var recovered = VoiceSettings.Load(root);
        File.Delete(path);
        Expect(!saved.Enabled && Math.Abs(saved.Speed - 1.2) < 1e-9 && recovered.Enabled, "voice settings did not persist/recover");
        tests.Add("Voice text cleaning (markdown, URLs, paths, secrets, lists, length), default voice choice and settings persistence; no audio played.");
        CheckVoiceEngine(root, tests);
    }

    private static void CheckVoiceEngine(string root, List<string> tests)
    {
        static void Expect(bool ok, string what) { if (!ok) throw new Exception("Voice engine: " + what); }
        var neural = new VoiceChoice("piper:en_US-ryan-high", "Ryan (neural)", "en-US", true);
        var woman = new VoiceChoice("piper:en_US-lessac-high", "Lessac (neural)", "en-US", false);
        var david = new VoiceChoice("d", "Microsoft David", "en-US", true);
        var mark = new VoiceChoice("m", "Microsoft Mark", "en-US", true);
        var zira = new VoiceChoice("z", "Microsoft Zira", "en-US", false);
        var all = new List<VoiceChoice> { zira, david, woman, mark, neural };
        var plan = VoiceEngine.Plan(all, null);
        Expect(plan[0] == neural && plan[1] == david && plan[2] == mark && plan[3] == zira && plan.Count == 4, "default plan should be neural male then David, Mark, Zira");
        Expect(VoiceEngine.Plan(all, "piper:en_US-lessac-high")[0] == woman && VoiceEngine.Plan(all, "z")[0] == zira, "saved voice should win");

        var spoken = new List<string>(); var notices = new List<string>();
        VoiceEngine.SpeakPlanAsync(plan, c => c.Id.StartsWith("piper:") ? throw new InvalidOperationException("engine missing") : Task.Run(() => spoken.Add(c.Id)), notices.Add).GetAwaiter().GetResult();
        Expect(spoken.SequenceEqual(new[] { "d" }) && notices.Count == 1 && notices[0].Contains("engine missing"), "neural failure should fall back to David with a notice");
        var failed = false;
        try { VoiceEngine.SpeakPlanAsync(plan, _ => throw new InvalidOperationException("all down"), null).GetAwaiter().GetResult(); } catch (InvalidOperationException) { failed = true; }
        Expect(failed, "total failure should surface");
        var cancelled = false;
        try { VoiceEngine.SpeakPlanAsync(plan, _ => throw new OperationCanceledException(), null).GetAwaiter().GetResult(); } catch (OperationCanceledException) { cancelled = true; }
        Expect(cancelled, "cancellation must not trigger fallback");

        var heart = new VoiceChoice("kokoro:af_heart", "Heart (Kokoro, US female)", "en-US", false);
        var emma = new VoiceChoice("kokoro:bf_emma", "Emma (Kokoro, British female)", "en-GB", false);
        var michael = new VoiceChoice("kokoro:am_michael", "Michael (Kokoro, US male)", "en-US", true);
        var kall = new List<VoiceChoice> { zira, david, woman, heart, emma, michael };
        Expect(VoiceCommands.Match(kall, "use Heart") == heart && VoiceCommands.Match(kall, "switch to Emma") == emma, "loose names should match");
        Expect(VoiceCommands.Match(kall, "zira") == zira && VoiceCommands.Match(kall, "Lessac") == woman && VoiceCommands.Match(kall, "nobody") == null, "windows/piper names and misses");
        Expect(VoiceCommands.BestOfGender(kall, "male") == michael || VoiceCommands.BestOfGender(kall, "male")!.Male, "male request should pick a male voice");
        Expect(!VoiceCommands.BestOfGender(kall, "female")!.Male, "female request should pick a female voice");
        var start = new VoiceSettings { Speed = 1.0, Volume = 0.5 };
        var changed = VoiceCommands.Apply(kall, start, new VoiceChange("emma", null, null, "slower", null, "louder", false), out var applied);
        Expect(changed.VoiceId == "kokoro:bf_emma" && changed.Speed == 0.85 && changed.Volume == 0.6 && !changed.Enabled && applied.Count == 4 && start.Speed == 1.0, "voice/speed/volume change on a copy");
        Expect(VoiceCommands.Apply(kall, start, new VoiceChange(null, null, 9, null, -3, null, null), out _) is { Speed: 1.8, Volume: 0 }, "speed and volume clamp");
        var unknown = false;
        try { VoiceCommands.Apply(kall, start, new VoiceChange("nobody", null, null, null, null, null, null), out _); } catch (ArgumentException) { unknown = true; }
        Expect(unknown, "unknown voice should be a readable error");
        var micOpen = new VoiceController(root, () => true, _ => { });
        Expect(!micOpen.StartSamples(new[] { heart }), "samples must be refused while the microphone is open");

        var voiceRoot = Path.Combine(root, "voice-catalog");
        var dir = PiperCatalog.VoicesDir(voiceRoot);
        Directory.CreateDirectory(Path.Combine(dir, "engine", "piper"));
        Expect(PiperCatalog.Discover(voiceRoot).Count == 0, "no engine means no neural voices");
        File.WriteAllText(PiperCatalog.ExePath(voiceRoot), "");
        File.WriteAllText(Path.Combine(dir, "en_US-ryan-high.onnx"), ""); File.WriteAllText(Path.Combine(dir, "en_US-ryan-high.onnx.json"), "{\"audio\":{\"sample_rate\":22050}}");
        File.WriteAllText(Path.Combine(dir, "bad.onnx"), ""); File.WriteAllText(Path.Combine(dir, "bad.onnx.json"), "{nope");
        File.WriteAllText(Path.Combine(dir, "orphan.onnx"), "");
        var found = PiperCatalog.Discover(voiceRoot);
        Expect(found.Count == 1 && found[0].Id == "piper:en_US-ryan-high" && found[0].Male && found[0].SampleRate == 22050, "voice discovery wrong");
        var args = PiperCatalog.Arguments(found[0], 0.5, null);
        Expect(args.Contains("--output_raw") && args[args.ToList().IndexOf("--length_scale") + 1] == "2", "speed should map to length_scale");
        Directory.Delete(voiceRoot, true);

        var old = Path.Combine(root, "data", "voice-settings.json");
        File.WriteAllText(old, "{\"Enabled\":true,\"VoiceId\":\"windows-david\",\"Speed\":1,\"Volume\":0.5}");
        var migrated = VoiceSettings.Load(root);
        File.Delete(old);
        Expect(migrated.VoiceId == null && migrated.StopShortcut == "Ctrl+Alt+S" && migrated.StopKey == (uint)Keys.S && migrated.StopModifiers == 3, "old settings should reset the voice and default the stop shortcut");

        Expect(StopSpeaking.IsStopKey(Keys.Escape, false, false, false) && !StopSpeaking.IsStopKey(Keys.Escape, true, false, false) && !StopSpeaking.IsStopKey(Keys.A, false, false, false), "Esc rule wrong");
        Expect(StopSpeaking.Describe(3, Keys.S) == "Ctrl+Alt+S" && StopSpeaking.IsValidShortcut(2, Keys.F9) && !StopSpeaking.IsValidShortcut(4, Keys.F9) && !StopSpeaking.IsValidShortcut(2, Keys.ControlKey), "shortcut validation wrong");

        using var first = new HotKey(0x4D70); using var second = new HotKey(0x4D71);
        first.Register(7, (uint)Keys.F24);
        var refused = false;
        try { second.Register(7, (uint)Keys.F24); } catch (System.ComponentModel.Win32Exception) { refused = true; }
        Expect(refused, "a conflicting global hotkey registration should be reported as a failure");

        var kokoroHeart = new VoiceChoice(KokoroCatalog.DefaultId, "Heart (Kokoro)", "en-US", false);
        var kokoroMichael = new VoiceChoice("kokoro:am_michael", "Michael (Kokoro)", "en-US", true);
        var withKokoro = new List<VoiceChoice> { zira, david, woman, mark, neural, kokoroMichael, kokoroHeart };
        var kPlan = VoiceEngine.Plan(withKokoro, null);
        Expect(kPlan[0] == kokoroHeart && kPlan[1] == woman && kPlan[2] == david && kPlan.Count == 5, "default should be Heart, then a female Piper voice, then Windows voices");
        Expect(VoiceEngine.Plan(withKokoro, "kokoro:am_michael")[0] == kokoroMichael, "saved Kokoro voice should win");

        var lex = new Dictionary<string, string> { ["minute"] = "m ˈ ɪ n ə t", ["file"] = "f ˈ I l", ["my"] = "m I", ["dot"] = "d ˈ ɑ t", ["git"] = "ɡ ˈ ɪ t", ["hub"] = "h ˈ ʌ b", ["version"] = "v ˈ ɜ ɹ ʒ ə n" };
        var extra = new Dictionary<string, string>();
        var norm = KokoroText.Normalize("myDot GitHub version 0.11.0 has 3 files and 1,250 minutes, 50%.", lex, extra);
        Expect(norm == "my Dot Git Hub version zero point eleven point zero has three files and one thousand two hundred fifty minutes, fifty percent.", $"Kokoro text prep wrong: {norm}");
        Expect(extra["minutes"] == "m ˈ ɪ n ə t s" && extra["files"] == "f ˈ I l z", "plural words missing from the lexicon should be built from the base word");
        // Acronyms missing from the Kokoro lexicon were silently dropped ("which holds the DNA" lost "DNA").
        var letters = new Dictionary<string, string> { ["d"] = "d ˈ i", ["n"] = "ˈ ɛ n", ["a"] = "A", ["p"] = "p ˈ i", ["i"] = "ˈ I", ["ok"] = "ˌ O k ˈ A", ["holds"] = "h ˈ O l d z" };
        var acr = new Dictionary<string, string>();
        var acrText = KokoroText.Normalize("It holds the DNA, the API, the APIs and OK, plus JSON.", letters, acr);
        Expect(acr["dna"] == "d ˈ i ˈ ɛ n A" && acr["api"] == "A p ˈ i ˈ I" && acr["apis"] == "A p ˈ i ˈ I z" && acr["json"] == "ʤ ˈ A s ə n" && !acr.ContainsKey("ok") && acrText.Contains("DNA"), $"acronyms not given pronunciations: {string.Join(";", acr)}");
        var cell = VoiceText.Clean("1. Nucleus, which holds the DNA. 2. Mitochondria, which make energy. 3. Cell membrane, which controls what enters and leaves.");
        var cellSpoken = string.Join(" ", VoiceText.Chunks(cell));
        Expect(cellSpoken.Contains("First, nucleus, which holds the DNA.") && cellSpoken.Contains("Second, mitochondria, which make energy.") && cellSpoken.Contains("Third, cell membrane, which controls what enters and leaves."), $"inline numbered list not spoken whole: {cellSpoken}");
        var kokoroRoot = Path.Combine(RealRoot, "data", "voices", "kokoro", "lexicon-us-en.txt");
        if (File.Exists(kokoroRoot))
        {
            var real = File.ReadLines(kokoroRoot).Select(l => (i: l.IndexOf(' '), l)).Where(x => x.i > 0).GroupBy(x => x.l[..x.i]).ToDictionary(g => g.Key, g => g.First().l[(g.First().i + 1)..]);
            var realExtra = new Dictionary<string, string>();
            KokoroText.Normalize(cell, real, realExtra);
            Expect(realExtra.ContainsKey("dna") && realExtra["dna"].Split(' ').Length >= 3, "real lexicon: DNA not given a pronunciation");
        }
        var quoted = VoiceText.Clean("Test four found a bug. The numbered list was spoken, but \"DNA\" was skipped. He said “hello there” and ‘maybe’ then 'ok', but don't drop it's or the dogs' bones.");
        Expect(quoted.Contains("but DNA was skipped.") && quoted.Contains("He said hello there and maybe then ok,") && quoted.Contains("don't drop it's or the dogs bones.") && !quoted.Any(c => "\"“”‘".Contains(c)), $"quoted text not spoken plainly: {quoted}");
        var quotedKokoro = KokoroText.Normalize(quoted, letters, new Dictionary<string, string>());
        Expect(!quotedKokoro.Contains('"') && quotedKokoro.Contains("DNA") && quotedKokoro.Contains("don't"), $"Kokoro text still has quote marks: {quotedKokoro}");
        var kokoroArgs = KokoroCatalog.Arguments("r", new KokoroVoice("kokoro:af_heart", "Heart", "en-US", false, 3, false), 0.5, "o.wav", "Hello.", null);
        Expect(kokoroArgs.Contains("--sid=3") && kokoroArgs.Contains("--kokoro-length-scale=2") && kokoroArgs[^1] == "Hello.", "Kokoro arguments wrong");

        var live = new VoiceEngine(RealRoot);
        if (live.KokoroVoices().Count > 0)
        {
            var wav = Path.Combine(Path.GetTempPath(), "myDot-selftest-kokoro.wav");
            Task.Run(() => live.RenderKokoroAsync(live.KokoroVoices()[0], "Hello John, this is a test of the voice. Can you hear it?", 1.0, wav, CancellationToken.None)).GetAwaiter().GetResult();
            using (var reader = new NAudio.Wave.AudioFileReader(wav)) Expect(reader.TotalTime.TotalSeconds > 2, "Kokoro rendered too little audio");
            File.Delete(wav);
            // Silent render: before the fix "DNA" produced no audio at all.
            var acronymWav = Path.Combine(Path.GetTempPath(), "myDot-selftest-acronym.wav");
            Task.Run(() => live.RenderKokoroAsync(live.KokoroVoices()[0], "DNA. DNA. DNA. DNA.", 1.0, acronymWav, CancellationToken.None)).GetAwaiter().GetResult();
            using (var reader = new NAudio.Wave.AudioFileReader(acronymWav)) Expect(reader.TotalTime.TotalSeconds > 1.5, $"Kokoro dropped the acronym DNA ({reader.TotalTime.TotalSeconds:0.0}s)");
            File.Delete(acronymWav);
            var quotedWav = Path.Combine(Path.GetTempPath(), "myDot-selftest-quoted.wav");
            Task.Run(() => live.RenderKokoroAsync(live.KokoroVoices()[0], VoiceText.Clean("\"DNA\". “DNA”. \"DNA\". ‘DNA’."), 1.0, quotedWav, CancellationToken.None)).GetAwaiter().GetResult();
            using (var reader = new NAudio.Wave.AudioFileReader(quotedWav)) Expect(reader.TotalTime.TotalSeconds > 1.5, $"Kokoro dropped quoted words ({reader.TotalTime.TotalSeconds:0.0}s)");
            File.Delete(quotedWav);
        }
        // Real neural stop latency (silent output) when the installed engine is present.
        if (live.PiperVoices().Count > 0 || live.KokoroVoices().Count > 0)
        {
            using var cts = new CancellationTokenSource();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var run = Task.Run(() => live.SpeakAsync(string.Join(" ", Enumerable.Repeat("This is a long test sentence for stopping.", 8)), new VoiceSettings { Volume = 0 }, cts.Token));
            Thread.Sleep(1500);
            cts.Cancel();
            var stoppedCleanly = false;
            try { run.Wait(3000); } catch (AggregateException e) when (e.InnerException is OperationCanceledException) { stoppedCleanly = true; }
            Expect(stoppedCleanly && clock.Elapsed.TotalSeconds < 4.5, "Stop did not end neural speech promptly");
            Expect(System.Diagnostics.Process.GetProcessesByName("piper").Length == 0 && System.Diagnostics.Process.GetProcessesByName("sherpa-onnx-offline-tts").Length == 0, "a TTS engine process was left running after Stop");
        }
        var aria = new VoiceChoice("edge:en-US-AriaNeural", $"Aria - US female ({EdgeCatalog.OnlineTag})", "en-US", false);
        var ava = new VoiceChoice("edge:en-US-AvaNeural", $"Ava - US female ({EdgeCatalog.OnlineTag})", "en-US", false);
        var guy = new VoiceChoice("edge:en-US-GuyNeural", $"Guy - US male ({EdgeCatalog.OnlineTag})", "en-US", true);
        var chatNatural = new VoiceChoice("chatterbox:natural", "Chatterbox Natural - local expressive neural", "en-US", false);
        var chatAnimated = new VoiceChoice("chatterbox:animated", "Chatterbox Animated - local, more emotional", "en-US", false);
        var rich = new List<VoiceChoice> { zira, david, woman, neural, kokoroHeart, kokoroMichael, aria, ava, guy, chatNatural, chatAnimated };
        Expect(VoicePicker.Choose(rich, null) == kokoroHeart && VoiceCommands.BestOfGender(rich, "male") == kokoroMichael && !EdgeCatalog.IsOnline("kokoro:af_heart"), "online/expressive voices must never be the automatic choice");
        Expect(VoicePicker.Choose(new List<VoiceChoice> { aria, guy, zira }, null) == zira && VoiceCommands.BestOfGender(new List<VoiceChoice> { guy, zira, david }, "male") == david, "online voices must not win by default when only Windows voices are local");
        var gated = VoiceEngine.Plan(rich, aria.Id, false);
        Expect(gated[0] == kokoroHeart && gated[1] == woman && !gated.Contains(aria) && gated.All(v => !EdgeCatalog.IsOnline(v.Id)), "online voice must be skipped while Allow online voices is off");
        var allowed = VoiceEngine.Plan(rich, aria.Id, true);
        Expect(allowed[0] == aria && allowed[1] == kokoroHeart && allowed[2] == woman && allowed[3] == david, "online voice then Kokoro, Piper, Windows when allowed");
        var chatPlan = VoiceEngine.Plan(rich, chatAnimated.Id, false);
        Expect(chatPlan[0] == chatAnimated && chatPlan[1] == kokoroHeart && chatPlan[2] == woman && chatPlan[3] == david, "Chatterbox falls back to Kokoro, Piper, Windows");
        var online = new List<string>(); var onlineNotices = new List<string>();
        VoiceEngine.SpeakPlanAsync(allowed, c => EdgeCatalog.IsOnline(c.Id) ? throw new InvalidOperationException("offline") : Task.Run(() => online.Add(c.Id)), onlineNotices.Add).GetAwaiter().GetResult();
        Expect(online.SequenceEqual(new[] { "kokoro:af_heart" }) && onlineNotices.Count == 1 && onlineNotices[0].Contains("Aria") && onlineNotices[0].Contains("offline"), "a failed online voice should fall back to Kokoro with one clear notice");
        Expect(VoiceCommands.Match(rich, "aria") == aria && VoiceCommands.Match(rich, "use Ava") == ava && VoiceCommands.Match(rich, "chatterbox animated") == chatAnimated && VoiceCommands.Match(rich, "guy") == guy, "online/expressive names should match loosely");
        Expect(VoiceCommands.FirstName(aria) == "Aria" && VoiceCommands.FirstName(chatNatural) == "Chatterbox Natural", "spoken sample names wrong");
        Expect(!new VoiceSettings().AllowOnline, "online voices must default off");
        var onlineSaved = new VoiceSettings { AllowOnline = true, VoiceId = aria.Id }; onlineSaved.Save(root);
        var onlineLoaded = VoiceSettings.Load(root); File.Delete(Path.Combine(root, "data", "voice-settings.json"));
        Expect(onlineLoaded.AllowOnline && onlineLoaded.VoiceId == aria.Id, "Allow online voices should persist without resetting the voice");
        var edgeRoot = Path.Combine(root, "edge-catalog");
        Expect(EdgeCatalog.Discover(edgeRoot).Count == 0 && ExpressiveCatalog.Discover(edgeRoot).Count == 0, "no helper means no online or expressive voices");
        Directory.CreateDirectory(Path.GetDirectoryName(EdgeCatalog.PythonPath(edgeRoot))!); Directory.CreateDirectory(Path.GetDirectoryName(EdgeCatalog.ScriptPath(edgeRoot))!);
        File.WriteAllText(EdgeCatalog.PythonPath(edgeRoot), ""); File.WriteAllText(EdgeCatalog.ScriptPath(edgeRoot), "");
        var edgeFound = EdgeCatalog.Discover(edgeRoot);
        Expect(edgeFound.Count == 6 && edgeFound.All(v => v.Name.Contains("Online (sends reply text to Microsoft)")) && edgeFound.Any(v => v.ShortName == "en-GB-SoniaNeural"), "Edge voices should be listed and clearly marked online");
        var edgeArgs = EdgeCatalog.Arguments(edgeRoot, edgeFound[0], 0.95, "o.mp3");
        Expect(edgeArgs[edgeArgs.ToList().IndexOf("--rate") + 1] == "-5" && edgeArgs[edgeArgs.ToList().IndexOf("--voice") + 1] == "en-US-AriaNeural", "Edge speed/voice arguments wrong");
        Directory.Delete(edgeRoot, true);
        Expect(EdgeCatalog.Classify(3, "REJECTED: Microsoft refused the connection (HTTP 403).\n").Contains("403") && EdgeCatalog.Classify(3, "").Contains("changed")
            && EdgeCatalog.Classify(2, "OFFLINE: could not reach the Microsoft voice service (OSError).").Contains("could not reach") && EdgeCatalog.Classify(4, "").Contains("failed"), "Edge failures should map to clear messages");
        tests.Add("Neural voice ranking (Kokoro default Heart, Piper then Windows fallback), Kokoro text prep/arguments/render, Windows fallback notice, cancellation without fallback, Piper discovery/arguments, settings migration, Esc/global stop shortcut rules, hotkey failure and real engine Stop latency; online (Edge) and Chatterbox voices: never automatic, Allow-online gating, fallback order Kokoro/Piper/Windows with one notice, name matching, discovery/marking, arguments and failure messages.");
    }

    private static void CheckComposer(string root, List<string> tests)
    {
        if (ComposerSettings.ForEnter(false, false, false) != EnterAction.Send || ComposerSettings.ForEnter(true, false, false) != EnterAction.Newline ||
            ComposerSettings.ForEnter(false, true, false) != EnterAction.Newline)
            throw new Exception("Enter key mapping is wrong.");
        if (ComposerSettings.CanSubmit("  \r\n", 0) || !ComposerSettings.CanSubmit("", 1) || !ComposerSettings.CanSubmit("hi", 0))
            throw new Exception("Empty-request rule is wrong.");
        if (ComposerSettings.AppendDictation("", " spoken ") != "spoken" || ComposerSettings.AppendDictation("typed", "spoken") != "typed spoken" ||
            ComposerSettings.AppendDictation("typed\r\n", "spoken") != "typed\r\nspoken")
            throw new Exception("Dictation append is wrong.");
        if (!ComposerSettings.AutoSendOnMicOff(root)) throw new Exception("Auto-send does not default on.");
        ComposerSettings.SetAutoSendOnMicOff(root, false);
        var off = !ComposerSettings.AutoSendOnMicOff(root);
        File.Delete(Path.Combine(root, "data", "composer-settings.json"));
        if (!off || !ComposerSettings.AutoSendOnMicOff(root)) throw new Exception("Auto-send setting did not persist/reset.");
        if (ComposerSettings.StopLabel(true) != "Stop and submit" || ComposerSettings.StopLabel(false) == "Stop and submit" ||
            ComposerSettings.DictatingLabel(false).Contains("submit"))
            throw new Exception("Stop label does not follow the auto-send setting.");
        tests.Add("Enter sends, Alt/Shift+Enter newline, empty rule, dictation append, auto-send setting default ON and persistence.");
    }

    // An appended message must leave every earlier rendered item equal so the form only redraws the tail.
    private static void CheckIncrementalView(List<string> tests)
    {
        // Regression for the 0.15.4/0.15.6 startup crash: an unchanged repeat render has common == starts.Count.
        var starts = new List<int> { 0, 10, 25 };
        if (MainForm.IncrementalCut(starts, 3, 40) != 40 || MainForm.IncrementalCut(starts, 1, 40) != 10 ||
            MainForm.IncrementalCut(starts, 0, 40) != 0 || MainForm.IncrementalCut(new List<int>(), 0, 0) != 0 ||
            MainForm.IncrementalCut(starts, 2, 20) != 20)
            throw new Exception("Incremental render cut offset is wrong (crashed startup when nothing had changed).");
        var t0 = DateTimeOffset.Parse("2026-12-23T10:00:00-05:00");
        var entries = new List<ConversationEntry>();
        for (var i = 0; i < 200; i++)
        {
            entries.Add(new("u" + i, "You", "question " + i, t0.AddMinutes(i * 2)));
            entries.Add(new("a" + i, "myDot", "answer " + i, t0.AddMinutes(i * 2 + 1)));
        }
        var before = ConversationView.Build(entries, true, new HashSet<string>());
        entries.Add(new("u200", "You", "next question", t0.AddMinutes(400)));
        entries.Add(new("a200", "myDot", "next answer", t0.AddMinutes(401)));
        var after = ConversationView.Build(entries, true, new HashSet<string>());
        var common = 0;
        while (common < before.Count && before[common].Equals(after[common])) common++;
        if (common < before.Count - 1) throw new Exception($"Appending changed {before.Count - common} earlier items; render would not be incremental.");
        if (after.Count != before.Count + 2) throw new Exception("Appended turn did not add exactly two items.");
        tests.Add("Conversation append leaves earlier items unchanged (only the old latest answer restyles), so render stays incremental.");
    }

    private static void CheckSpeechPipeline(List<string> tests)
    {
        var log = new List<string>();
        var chunks = new[] { "one", "two", "three" };
        SpeechPipeline.RunAsync(chunks,
            async (text, ct) => { log.Add("synth-start " + text); await Task.Delay(40, ct); log.Add("synth-end " + text); return text; },
            async (item, ct) => { log.Add("play-start " + item); await Task.Delay(120, ct); log.Add("play-end " + item); },
            item => log.Add("dispose " + item), CancellationToken.None).GetAwaiter().GetResult();
        var order = string.Join(",", log);
        if (log.IndexOf("synth-start two") > log.IndexOf("play-end one") || log.IndexOf("synth-start two") < log.IndexOf("play-start one") - 1)
            throw new Exception("Next chunk was not synthesized while the current one played: " + order);
        if (log.IndexOf("synth-end three") > log.IndexOf("play-end two")) throw new Exception("Third chunk was not ready before the second finished: " + order);
        if (log.Count(l => l.StartsWith("dispose")) != 3) throw new Exception("Chunks were not all disposed: " + order);
        // Cancellation during playback disposes everything, including a chunk synthesized ahead.
        log.Clear();
        using var cts = new CancellationTokenSource();
        try
        {
            SpeechPipeline.RunAsync(chunks, async (text, ct) => { await Task.Delay(10, ct); return text; },
                async (item, ct) => { cts.CancelAfter(30); await Task.Delay(1000, ct); }, item => log.Add("dispose " + item), cts.Token).GetAwaiter().GetResult();
            throw new Exception("Cancelled pipeline completed.");
        }
        catch (OperationCanceledException) { }
        if (log.Count != 2) throw new Exception("Cancelled pipeline leaked chunks: " + string.Join(",", log));
        tests.Add("Speech pipeline synthesizes the next chunk during playback (fakes, no audio) and cleans up on cancel.");
    }

    private static void CheckMemoryResidency(List<string> tests)
    {
        var now = DateTimeOffset.UtcNow;
        if (ParakeetResidency.Wanted(ListenState.Private) || ParakeetResidency.Wanted(ListenState.Off) || !ParakeetResidency.Wanted(ListenState.Listening) || !ParakeetResidency.Wanted(ListenState.Dictating))
            throw new Exception("Parakeet residency states wrong.");
        if (ParakeetResidency.ShouldUnload(ListenState.Private, now - TimeSpan.FromMinutes(1), now) || !ParakeetResidency.ShouldUnload(ListenState.Private, now - TimeSpan.FromMinutes(4), now)
            || ParakeetResidency.ShouldUnload(ListenState.Listening, now - TimeSpan.FromMinutes(10), now) || ParakeetResidency.ShouldUnload(ListenState.Off, null, now))
            throw new Exception("Parakeet unload grace period wrong.");
        var tree = ProcessTree.Descendants(1, new[] { (1, 0), (2, 1), (3, 2), (4, 9), (5, 3) });
        if (!tree.OrderBy(x => x).SequenceEqual(new[] { 2, 3, 5 })) throw new Exception("Process tree walk wrong: " + string.Join(",", tree));
        tests.Add("Parakeet is wanted only while Listening/Dictating and unloads after 3 minutes of Private/Off; process-tree walk finds descendants.");
    }

    private static void CheckNoWordsDropped(List<string> tests)
    {
        var reply = "Passed to the worker: quoted text is being skipped aloud, which may be the real cause. The numbered list was spoken, but \"DNA\" was skipped.";
        var chunks = VoiceText.Chunks(VoiceText.Clean(reply));
        var heard = new List<string>();
        var slow = 0;
        // Fake slow engine: synthesis is slower than playback and the first attempt of every second chunk stalls then retries.
        SpeechPipeline.RunAsync(chunks, async (text, ct) => { if (slow++ % 2 == 1) await Task.Delay(120, ct); await Task.Delay(30, ct); return text; },
            async (item, ct) => { await Task.Delay(5, ct); heard.Add(item); }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        var spoken = string.Join(" ", heard);
        foreach (var word in new[] { "Passed", "worker", "quoted", "skipped", "aloud", "DNA", "cause", "numbered" })
            if (!spoken.Contains(word, StringComparison.Ordinal)) throw new Exception($"Word '{word}' was dropped by a slow engine: {spoken}");

        var lexPath = Path.Combine(RealRoot, "data", "voices", "kokoro", "lexicon-us-en.txt");
        if (File.Exists(lexPath))
        {
            var lexicon = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(lexPath)) { var i = line.IndexOf(' '); if (i > 0) lexicon.TryAdd(line[..i], line[(i + 1)..]); }
            var extra = new Dictionary<string, string>();
            var unresolved = new List<string>();
            KokoroText.Normalize("The quoted, walked, stopped, hoped, quickly, trying, flagging, blockers, worker-side zzxqv words were weirdly unlistedly handled.", lexicon, extra, unresolved);
            foreach (var w in new[] { "quoted", "walked", "trying", "quickly", "zzxqv" })
                if (!lexicon.ContainsKey(w) && !extra.ContainsKey(w)) throw new Exception($"'{w}' would be silently dropped by Kokoro");
            if (unresolved.Count > 0) throw new Exception("Unspeakable words: " + string.Join(",", unresolved));
            if (!extra["quoted"].EndsWith("ɪ d", StringComparison.Ordinal)) throw new Exception("quoted should end with the -ed syllable: " + extra["quoted"]);
        }
        if (VoiceTrace.Suspicious(10, 5) || !VoiceTrace.Suspicious(20, 2)) throw new Exception("Trace suspicion thresholds wrong.");
        VoiceTimeouts.Favor = true; var favored = VoiceTimeouts.Of(60);
        VoiceTimeouts.Favor = false; var plain = VoiceTimeouts.Of(60);
        VoiceTimeouts.Favor = true;
        if (favored <= plain) throw new Exception("Completeness setting did not extend timeouts.");
        tests.Add("Fake slow engine speaks every word in order; derived pronunciations cover -ed/-ing/-ly words; completeness lengthens timeouts.");
    }

    private static void CheckSpokenLists(List<string> tests)
    {
        var reply = "I have five questions:\n1. What is the budget?\n2. Who approves it?\n3. When is it due?\n4. Where does it run?\n5. Why now?\n\nAnd a table:\n| a | b |\n|---|---|\n| 1 | 2 |";
        var cleaned = VoiceText.Clean(reply);
        var heard = new List<string>();
        SpeechPipeline.RunAsync(VoiceText.Chunks(cleaned), (text, ct) => Task.FromResult(text),
            (item, ct) => { heard.Add(item); return Task.CompletedTask; }, _ => { }, CancellationToken.None).GetAwaiter().GetResult();
        var all = string.Join(" ", heard);
        var positions = new[] { "First, what is the budget?", "Second, who approves it?", "Third, when is it due?", "Fourth, where does it run?", "Fifth, why now?", "The table is on screen." }
            .Select(p => all.IndexOf(p, StringComparison.Ordinal)).ToArray();
        if (positions.Any(p => p < 0) || positions.Zip(positions.Skip(1), (a, b) => a < b).Any(ok => !ok)) throw new Exception("Numbered items were not all spoken in order: " + all);
        var bullets = VoiceText.Clean("Plan:\n- Alpha thing\n* Beta thing\n+ Gamma thing");
        if (!bullets.Contains("Alpha thing.") || !bullets.Contains("Beta thing.") || !bullets.Contains("Gamma thing.")) throw new Exception("Bullets were dropped: " + bullets);
        tests.Add("Numbered and bulleted list items are all spoken in order with ordinals; only tables/code are skipped (fake audio).");
    }
    private static void CheckClipboardImages(List<string> tests)
    {
        var dib = new byte[40 + 16];
        BitConverter.GetBytes(40).CopyTo(dib, 0); BitConverter.GetBytes(2).CopyTo(dib, 4); BitConverter.GetBytes(2).CopyTo(dib, 8);
        BitConverter.GetBytes((short)1).CopyTo(dib, 12); BitConverter.GetBytes((short)24).CopyTo(dib, 14); BitConverter.GetBytes(16).CopyTo(dib, 20);
        for (var i = 40; i < dib.Length; i++) dib[i] = 200;
        var bmp = ClipboardInbox.DibToBmp(dib) ?? throw new Exception("A valid DIB was rejected.");
        if (ClipboardInbox.SniffImageExtension(bmp) != ".bmp") throw new Exception("DIB-to-BMP wrapper is not a BMP.");
        var png = ClipboardInbox.ToPng(bmp) ?? throw new Exception("DIB was not converted to PNG.");
        if (ClipboardInbox.SniffImageExtension(png) != ".png") throw new Exception("Converted clipboard image is not a PNG.");
        if (ClipboardInbox.SniffImageExtension(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }) != ".jpg" || ClipboardInbox.SniffImageExtension("GIF89a"u8.ToArray()) != ".gif" ||
            ClipboardInbox.SniffImageExtension("RIFF\0\0\0\0WEBP"u8.ToArray()) != ".webp" || ClipboardInbox.SniffImageExtension("plain text here"u8.ToArray()) != null)
            throw new Exception("Image signature detection is wrong.");
        if (!ClipboardInbox.IsMetadataFormat("CanUploadToCloudClipboard") || !ClipboardInbox.IsMetadataFormat("CanIncludeInClipboardHistory") || ClipboardInbox.IsMetadataFormat("PNG"))
            throw new Exception("Clipboard metadata formats are not filtered correctly.");
        tests.Add("Clipboard images are detected by signature; DIBs convert to PNG; metadata formats are dropped.");
    }

    private static void CheckGreeting(List<string> tests)
    {
        static void Expect(bool ok, string what) { if (!ok) throw new Exception("Greeting: " + what); }
        Expect(VoiceGreeting.Text == "Hi, I'm Cortana. Would you like me to take notes?" && VoiceGreeting.SpokenText == "Hi, I'm Court Anna. Would you like me to take notes?", "greeting text changed");
        var settings = new VoiceSettings { Enabled = false };
        Expect(settings.GreetAtStartup && System.Text.Json.JsonSerializer.Deserialize<VoiceSettings>("{\"Enabled\":false}")!.GreetAtStartup, "greeting must default ON, including old settings files");
        var now = DateTimeOffset.UtcNow;
        Expect(VoiceGreeting.ShouldGreet(settings, null, now), "greeting is allowed even when spoken replies are off");
        Expect(VoiceGreeting.ShouldGreet(settings, now.AddMinutes(-5), now), "a later real start must greet");
        Expect(!VoiceGreeting.ShouldGreet(settings, now.AddSeconds(-10), now), "a relaunch loop must not repeat the greeting");
        settings.GreetAtStartup = false;
        Expect(!VoiceGreeting.ShouldGreet(settings, null, now), "the setting must turn the greeting off");
        tests.Add("Startup greeting: exact text, default ON (also for old settings files), allowed with spoken replies off, relaunch-loop guard, setting off (no audio produced).");
    }

    private static void CheckConversationView(List<string> tests)
    {
        static void Expect(bool ok, string what) { if (!ok) throw new Exception("Conversation view: " + what); }
        var t0 = DateTimeOffset.Parse("2026-12-23T10:00:00-05:00");
        var n = 0;
        ConversationEntry E(string who, string text) => new("e" + ++n, who, text, t0.AddMinutes(n));
        var worker = "[worker update]\n{\"id\":\"1\",\"state\":\"result-ready\",\"objective\":\"Find the budget file\",\"result\":\"" + new string('x', 2000) + "\"}";
        var entries = new List<ConversationEntry>
        {
            E("You", "[myDot startup]\nread the source prompt"), E("myDot", "Ready."),
            E("You", "What is the budget?"), E("myDot", "Checking now."), E("Software update", "Checking inbox.mjs"), E("Software update", "Updated to v0.13.3"), E("Software update", "Release validation failed: x"), E("myDot", "The budget is $5."),
            E("You", worker), E("myDot", "The worker found the file."),
            E("You", new string('p', 2000)), E("myDot", "Got your paste.")
        };
        var hidden = ConversationView.Build(entries, true, new HashSet<string>());
        var summary = hidden.First(i => i.Body.StartsWith("[worker update]"));
        Expect(summary.Summary == "Worker update: Find the budget file - result-ready" && summary.Collapsed, "worker update was not one summary line");
        Expect(hidden.Where(i => i.Body == "Ready." || i.Body.StartsWith("[myDot startup]")).All(i => i.Collapsed), "startup turn was not collapsed");
        Expect(hidden.First(i => i.Body == "Checking now.").Collapsed && !hidden.First(i => i.Body == "The budget is $5.").Collapsed, "only the final reply should stay open");
        Expect(hidden.First(i => i.Body.StartsWith("ppp")).Collapsed, "long pasted request was not collapsed");
        Expect(hidden.Count(i => i.Latest) == 1 && hidden.Single(i => i.Latest).Body == "Got your paste.", "latest answer is not the newest reply");
        Expect(hidden.First(i => i.Body == "The budget is $5.").Final && hidden.First(i => i.Body == "The budget is $5.").Heading == "Cortana - ANSWER", "final reply lacks text label");
        var expanded = ConversationView.Build(entries, true, new HashSet<string> { summary.EntryId });
        Expect(!expanded.First(i => i.EntryId == summary.EntryId).Collapsed && expanded.First(i => i.EntryId == summary.EntryId).Collapsible, "expand did not open the entry");
        var notice = hidden.First(i => i.Kind == ViewKind.Note);
        Expect(notice.Heading == "System" && notice.Collapsed && notice.Summary == "Software update: Updated to v0.13.3", "host notice is not a collapsed System line");
        Expect(hidden.All(i => i.Heading is "You" or "System" || i.Heading.StartsWith("Cortana")), "extra speaker label shown");
        Expect(hidden.Count(i => i.Kind == ViewKind.Note) == 2 && !hidden.Any(i => i.Body.Contains("inbox.mjs")), "updater progress leaked into the Conversation");
        var all = ConversationView.Build(entries, false, new HashSet<string>());
        Expect(all.All(i => !i.Collapsed && !i.Collapsible) && all.Count == entries.Count - 1, "Show all dropped or collapsed history");
        var md = Markdown.Parse("> **COPILOT:** **Done.** Use `x` and *this*\n>\n> - **Turn:** divider\n> 1. next\n```\ncode **kept**\n```");
        var rendered = string.Join("\n", md.Select(l => l.Prefix + string.Concat(l.Spans.Select(x => x.Text))));
        Expect(rendered == "COPILOT: Done. Use x and this\n\n\u2022 Turn: divider\n1. next\ncode **kept**", "markdown not rendered cleanly: " + rendered);
        Expect(md[0].Spans.Any(x => x.Bold) && md[0].Spans.Any(x => x.Code) && md[0].Spans.Any(x => x.Italic) && md[^1].Code, "markdown styles missing");
        Expect(!Markdown.Plain("> **a** **b").Contains('*') && !Markdown.Plain("> hi").Contains('>'), "literal markers remain");
        tests.Add("Conversation view: startup and worker-update noise collapses to one line, only each turn's final reply is prominent, the latest answer is identified, Show all keeps every entry.");
    }

    private static void CheckContinuity(string root, List<string> tests)
    {
        var first = new ConversationStore(root);
        first.Add("You", "Prior conversation", "saved-message");
        first.SaveDraft("Unsent draft");
        var next = new ConversationStore(root);
        if (next.Composer.Draft != "Unsent draft" || next.Entries.All(e => e.Text != "Prior conversation"))
            throw new Exception("Conversation or draft was not recovered.");
        var pending = next.Queue("Dispatch exactly once");
        var crashed = new ConversationStore(root);
        if (crashed.Composer.Pending.Single().Id != pending.Id) throw new Exception("Pending request was lost before acknowledgment.");
        crashed.Acknowledge(pending.Id, pending.Text, DateTimeOffset.UtcNow);
        crashed.Acknowledge(pending.Id, pending.Text, DateTimeOffset.UtcNow);
        var recovered = new ConversationStore(root);
        if (recovered.Composer.Pending.Count != 0 || recovered.Entries.Count(e => e.Id == $"request:{pending.Id}") != 1)
            throw new Exception("Acknowledgment replay duplicated or lost the request.");
        var withFile = recovered.Queue("Has attachment", new() { new PasteItem(@"C:\inbox\a.png", "image", "a.png", 12, "test") });
        var reloaded = new ConversationStore(root);
        if (reloaded.Composer.Pending.Single(p => p.Id == withFile.Id).Attachments?.Single().Name != "a.png")
            throw new Exception("Pending request lost its pasted attachments.");
        reloaded.Acknowledge(withFile.Id, withFile.Text, DateTimeOffset.UtcNow);
        if (!StartupRegistration.Command(root).Contains("--startup") || !StartupRegistration.Command(root).StartsWith('"'))
            throw new Exception("Sign-in command cannot safely reopen this project.");
        tests.Add("Conversation and draft recover; accepted-request acknowledgment is durable and idempotent; sign-in command is quoted (no actual registration or microphone).");
    }

    private static void CheckUpdateValidation(string root, List<string> tests)
    {
        var updates = Path.Combine(root, "data", "updates");
        var stage = Path.Combine(updates, $"stage-{Guid.NewGuid()}");
        var manifest = Path.Combine(updates, "pending.json");
        Directory.CreateDirectory(stage);
        var executable = Path.Combine(stage, "myDot.exe");
        var app = Path.Combine(root, "app");
        var userFile = Path.Combine(app, "user-note.txt");
        try
        {
            File.Copy(Environment.ProcessPath!, executable);
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(executable)));
            void Save(string path, string digest) => ConversationStore.Save(manifest, new
            {
                root, stage, version = "test", files = new[] { new { path, sha256 = digest } }
            });
            Save("myDot.exe", hash);
            if (SoftwareUpdate.Validate(root, manifest) != "test") throw new Exception("Valid staged update was rejected.");
            Directory.CreateDirectory(app);
            File.WriteAllText(userFile, "Unrelated user work");
            try { SoftwareUpdate.Validate(root, manifest); throw new Exception("Unmanaged app files were accepted for deletion."); }
            catch (IOException) { }
            if (File.ReadAllText(userFile) != "Unrelated user work") throw new Exception("Update validation changed user work.");
            File.Delete(userFile);
            Directory.Delete(app);
            Save("..\\outside.exe", hash);
            try { SoftwareUpdate.Validate(root, manifest); throw new Exception("Update path traversal was accepted."); }
            catch (IOException) { }
            Save("myDot.exe", new string('0', 64));
            try { SoftwareUpdate.Validate(root, manifest); throw new Exception("Modified update was accepted."); }
            catch (IOException) { }
            tests.Add("Staged Windows release is signature/hash checked; changed payloads, path traversal and deletion of unmanaged files are rejected (installer was not launched).");
        }
        finally
        {
            if (File.Exists(manifest)) File.Delete(manifest);
            if (File.Exists(executable)) File.Delete(executable);
            if (File.Exists(userFile)) File.Delete(userFile);
            if (Directory.Exists(app)) Directory.Delete(app);
            Directory.Delete(stage);
            Directory.Delete(updates);
        }
    }

    private static void CheckUpdateSafety(List<string> tests)
    {
        var temp = Path.Combine(Path.GetTempPath(), "myDot-safety-" + Guid.NewGuid());
        var updates = Path.Combine(temp, "data", "updates");
        var good = Path.Combine(updates, "known-good");
        try
        {
            Directory.CreateDirectory(Path.Combine(good, "v0.1.0-a"));
            Directory.CreateDirectory(Path.Combine(good, "v0.2.0-b"));
            Directory.CreateDirectory(Path.Combine(good, "v0.3.0-c"));
            File.WriteAllText(Path.Combine(good, "v0.1.0-a.json"), "{\"version\":\"0.1.0\",\"savedAt\":\"2026-01-01T00:00:00Z\",\"verified\":true}");
            File.WriteAllText(Path.Combine(good, "v0.2.0-b.json"), "{\"version\":\"0.2.0\",\"savedAt\":\"2026-02-01T00:00:00Z\",\"verified\":true}");
            File.WriteAllText(Path.Combine(good, "v0.3.0-c.json"), "{\"version\":\"0.3.0\",\"savedAt\":\"2026-03-01T00:00:00Z\",\"verified\":false}");
            File.WriteAllText(Path.Combine(good, "orphan.json"), "{\"version\":\"9.9.9\",\"savedAt\":\"2026-04-01T00:00:00Z\"}");
            if (UpdateSafety.KnownGood(temp).Count != 3) throw new Exception("Known-good listing wrong (orphan sidecar must be ignored).");
            if (UpdateSafety.Previous(temp, "0.4.0")?.Version != "0.2.0") throw new Exception("Rollback target should be the newest verified copy.");
            if (UpdateSafety.Previous(temp, "0.2.0")?.Version != "0.1.0") throw new Exception("Rollback target must not be the running version.");
            if (UpdateSafety.IsBlocked(temp, "0.4.0")) throw new Exception("Nothing should be blocked yet.");
            File.WriteAllText(Path.Combine(updates, "blocked-versions.json"), "{\"versions\":[{\"version\":\"0.4.0\",\"reason\":\"x\"}]}");
            if (!UpdateSafety.IsBlocked(temp, "0.4.0") || UpdateSafety.IsBlocked(temp, "0.4.1")) throw new Exception("Blocked-version lookup wrong.");
            if (UpdateSafety.ShouldReportHealthy(false, true, true) || UpdateSafety.ShouldReportHealthy(true, false, true) ||
                UpdateSafety.ShouldReportHealthy(true, true, false) || !UpdateSafety.ShouldReportHealthy(true, true, true))
                throw new Exception("Healthy needs UI, runtime and listening state.");
            UpdateSafety.WriteHealthy(temp, "0.4.1");
            using (var marker = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(updates, "healthy.json"))))
                if (marker.RootElement.GetProperty("version").GetString() != "0.4.1" || marker.RootElement.GetProperty("pid").GetInt32() != Environment.ProcessId)
                    throw new Exception("Healthy marker content wrong.");
            File.WriteAllText(Path.Combine(updates, "rollback-notice.json"), "{\"text\":\"Update to v0.4.1 failed.\\nv0.2.0 is back.\"}");
            if (UpdateSafety.TakeNotice(temp) != "Update to v0.4.1 failed. v0.2.0 is back." || UpdateSafety.TakeNotice(temp) != null)
                throw new Exception("Rollback notice must be one line and shown once.");
            tests.Add("Update safety: known-good listing/rollback target, blocked versions, healthy-marker gate and one-time rollback notice (temp folder; no microphone).");
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    private static void CheckGain(List<string> tests)
    {
        var endpoints = new List<FakeEndpoint>();
        using (var recorder = new AudioRecorder(() =>
        {
            var endpoint = new FakeEndpoint(new FakeInput { CallbackOnDispose = true });
            endpoint.InputDevice.BeforeStart = () =>
            {
                if (endpoint.CurrentLevel != 1f) throw new Exception("Gain was not set before capture started.");
                endpoint.CurrentLevel = 0.2f;
            };
            endpoints.Add(endpoint);
            return endpoint;
        }))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                recorder.Start();
                var endpoint = endpoints[^1];
                if (endpoint.CurrentLevel != 1f || recorder.GainCorrections != 1 || recorder.SignalLevel < 0.49f)
                    throw new Exception("Capture-open gain drift was not corrected or signal measurement failed.");
                endpoint.CurrentLevel = 0.15f;
                recorder.MaintainInputLevel();
                if (endpoint.CurrentLevel != 1f || recorder.GainCorrections != 2)
                    throw new Exception("Mid-recording gain drift was not corrected.");
                var audio = recorder.StopAsync().GetAwaiter().GetResult();
                using var wav = new WaveFileReader(new MemoryStream(audio));
                if (wav.WaveFormat.SampleRate != 16000 || wav.WaveFormat.BitsPerSample != 16 || wav.WaveFormat.Channels != 1)
                    throw new Exception("Speech capture format changed.");
                var writes = endpoint.Writes;
                endpoint.CurrentLevel = 0.3f;
                recorder.MaintainInputLevel();
                if (endpoint.Writes != writes || !endpoint.Disposed || recorder.SignalLevel != 0)
                    throw new Exception("Gain control survived capture stop or capture callback disposal was blocked.");
            }
        }
        tests.Add("Each listen sets maximum gain before capture; capture-open and mid-recording drift is corrected; idle gain is untouched; concurrent capture disposal does not deadlock (fake endpoints).");
        foreach (var endpoint in new[]
        {
            new FakeEndpoint(new FakeInput()) { RefuseWrites = true },
            new FakeEndpoint(new FakeInput()) { Muted = true },
            new FakeEndpoint(new FakeInput { ThrowOnStart = true })
        })
        {
            using var recorder = new AudioRecorder(() => endpoint);
            try { recorder.Start(); throw new Exception("Invalid capture/gain configuration was accepted."); }
            catch (IOException) { }
            if (recorder.IsOpen || !endpoint.Disposed || endpoint.InputDevice.Running)
                throw new Exception("Gain/capture setup failure leaked microphone resources.");
        }
        var drifting = new FakeEndpoint(new FakeInput());
        using (var recorder = new AudioRecorder(() => drifting))
        {
            recorder.Start();
            drifting.CurrentLevel = 0.1f;
            drifting.RefuseWrites = true;
            try { recorder.MaintainInputLevel(); throw new Exception("Uncorrectable gain drift was hidden."); }
            catch (IOException) { recorder.Dispose(); }
            if (recorder.IsOpen || !drifting.Disposed) throw new Exception("Failed gain enforcement retained capture.");
        }
        using (var recorder = new AudioRecorder(() => throw new IOException("Simulated endpoint acquisition failure.")))
        {
            try { recorder.Start(); throw new Exception("Endpoint acquisition failure was ignored."); }
            catch (IOException) { }
            if (recorder.IsOpen) throw new Exception("Endpoint acquisition failure left capture open.");
        }
        tests.Add("Muted endpoints, refused input-level writes, recording-start errors and endpoint acquisition failures are reported and cleaned up; uncorrectable drift is surfaced for discard.");
    }

    private static void CheckActivation(List<string> tests)
    {
        var name = $"myDot.Test.{Guid.NewGuid():N}";
        var shows = 0;
        using (var activation = new SingleInstanceActivation(() => Interlocked.Increment(ref shows), name))
        {
            for (var attempt = 0; attempt < 3; attempt++)
                if (!SingleInstanceActivation.ShowExistingAsync(name).GetAwaiter().GetResult())
                    throw new Exception("Existing instance did not acknowledge a reopen request.");
            if (shows != 3) throw new Exception("Reopening spawned or missed a window activation.");
        }
        tests.Add("Repeated current-user pipe activations reach the existing instance and the listener shuts down cleanly.");
    }

    private static void CheckWindow(string root, List<string> tests)
    {
        using var window = new NonShowingForm { AutoSize = false, Bounds = new Rectangle(47, 53, 947, 733) };
        var status = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
        window.Controls.Add(status);
        var bounds = window.Bounds;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            status.Text = "LISTENING - stop and submit; microphone level enforced at 100%";
            window.PerformLayout();
            WindowPreferences.Reveal(window, FormWindowState.Normal);
            status.Text = "Transcribing locally (microphone CLOSED)...";
            window.PerformLayout();
            WindowPreferences.Reveal(window, FormWindowState.Normal);
            if (window.Bounds != bounds || window.WindowState != FormWindowState.Normal)
                throw new Exception("Listening/transcript presentation changed user-selected window bounds.");
        }
        window.WindowState = FormWindowState.Maximized;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            status.Text = "LISTENING - stop and review (not sent)";
            window.PerformLayout();
            WindowPreferences.Reveal(window, FormWindowState.Maximized);
            status.Text = "Transcribing locally (microphone CLOSED)...";
            window.PerformLayout();
            WindowPreferences.Reveal(window, FormWindowState.Maximized);
            if (window.WindowState != FormWindowState.Maximized)
                throw new Exception("Presenting a listening/transcript update restored a maximized window to normal.");
        }
        window.WindowState = FormWindowState.Minimized;
        WindowPreferences.Reveal(window, FormWindowState.Maximized);
        if (window.WindowState != FormWindowState.Maximized)
            throw new Exception("A minimized maximized window lost its maximized state.");
        window.WindowState = FormWindowState.Normal;
        window.Bounds = bounds;
        WindowPreferences.Save(root, window, FormWindowState.Normal);
        var saved = WindowPreferences.Load(root);
        if (saved == null || saved.Width != bounds.Width || saved.Height != bounds.Height || saved.Maximized)
            throw new Exception("User window dimensions did not persist.");
        if (window.IsHandleCreated) throw new Exception("Window regression tests created a visible native window.");
        File.WriteAllText(Path.Combine(root, "data", "window-settings.json"), "{broken");
        if (WindowPreferences.Load(root) != null) throw new Exception("Invalid window settings prevented safe fallback.");
        tests.Add("User-resized bounds survive repeated listening/transcript presentation; maximized and minimized-to-maximized reopening preserves state; dimensions persist and invalid settings recover (non-showing form).");
    }

    private sealed class NonShowingForm : Form
    {
        protected override void SetVisibleCore(bool value) { }
    }

    private sealed class FakeEndpoint(FakeInput input) : IMicrophoneEndpoint
    {
        public FakeInput InputDevice => input;
        public IWaveIn Input => input;
        public string Name => "Fake capture endpoint";
        public float CurrentLevel = 0.3f;
        public bool RefuseWrites, Disposed;
        public int Writes;
        public bool Muted { get; set; }
        public float Level
        {
            get => CurrentLevel;
            set { Writes++; if (!RefuseWrites) CurrentLevel = value; }
        }
        public void Dispose() { Disposed = true; input.Dispose(); }
    }

    private sealed class FakeInput : IWaveIn
        {
            public WaveFormat WaveFormat { get; set; } = new WaveFormat(16000, 16, 1);
            public event EventHandler<WaveInEventArgs>? DataAvailable;
            public event EventHandler<StoppedEventArgs>? RecordingStopped;
            public bool Running, Disposed;
            public bool ThrowOnStart, CallbackOnDispose;
            public Action? BeforeStart;
            public void StartRecording()
            {
                BeforeStart?.Invoke();
                if (ThrowOnStart) throw new IOException("Simulated recording-start failure.");
                Running = true;
                var samples = new byte[320];
                for (var index = 1; index < samples.Length; index += 2) samples[index] = 64;
                DataAvailable?.Invoke(this, new WaveInEventArgs(samples, samples.Length));
            }
            public void StopRecording() { Running = false; RecordingStopped?.Invoke(this, new StoppedEventArgs()); }
            public void Fail() { Running = false; RecordingStopped?.Invoke(this, new StoppedEventArgs(new IOException("Simulated capture failure."))); }
            public void Dispose()
            {
                Disposed = true; Running = false;
                if (CallbackOnDispose &&
                    !Task.Run(() => DataAvailable?.Invoke(this, new WaveInEventArgs(new byte[320], 320))).Wait(TimeSpan.FromSeconds(2)))
                    throw new Exception("Disposing capture deadlocked a data callback.");
            }
    }
}
