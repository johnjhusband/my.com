namespace MyDot;

// Application entry point: command-line diagnostics modes, single-instance guard and the main window startup.
/// <summary>Process entry point and diagnostic command-line modes.</summary>
internal static class Program
{
    // Synthesizes silently (volume 0) to prove the offline voice pipeline works; writes data\voice-check.json.
    private static int VoiceCheck(string root)
    {
        var engine = new VoiceEngine(root);
        var voices = engine.Voices();
        var chosen = VoicePicker.Choose(voices, null);
        string? error = null;
        try { engine.SpeakAsync("Voice check.", new VoiceSettings { Volume = 0 }, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception e) { error = e.ToString(); }
        engine.Dispose();
        File.WriteAllText(Path.Combine(root, "data", "voice-check.json"),
            System.Text.Json.JsonSerializer.Serialize(new { voices, chosen, error }));
        return error == null ? 0 : 1;
    }

    private const string SampleText = "Hello John. This is a short sample of my voice. All systems are running, and nothing needs your attention.";

    // Renders a short sample WAV per installed neural voice and reports duration and sample rate.
    private static int VoiceSamples(string root, string folder, string sampleText)
    {
        Directory.CreateDirectory(folder);
        var engine = new VoiceEngine(root);
        var report = new List<object>();
        var failed = false;
        foreach (var voice in engine.KokoroVoices())
        {
            var path = Path.Combine(folder, voice.Id[KokoroCatalog.Prefix.Length..] + ".wav");
            try
            {
                engine.RenderKokoroAsync(voice, sampleText, 1.0, path, CancellationToken.None).GetAwaiter().GetResult();
                using var reader = new NAudio.Wave.WaveFileReader(path);
                report.Add(new { voice.Id, voice.Name, path, seconds = Math.Round(reader.TotalTime.TotalSeconds, 2), sampleRate = reader.WaveFormat.SampleRate, bytes = new FileInfo(path).Length });
            }
            catch (Exception e) { failed = true; report.Add(new { voice.Id, error = e.Message }); }
        }
        foreach (var voice in engine.PiperVoices())
        {
            var path = Path.Combine(folder, voice.Id[PiperCatalog.Prefix.Length..] + ".wav");
            try
            {
                engine.RenderPiperAsync(voice, sampleText, 0.95, path, CancellationToken.None).GetAwaiter().GetResult();
                using var reader = new NAudio.Wave.WaveFileReader(path);
                report.Add(new { voice.Id, voice.Name, path, seconds = Math.Round(reader.TotalTime.TotalSeconds, 2), sampleRate = reader.WaveFormat.SampleRate, bytes = new FileInfo(path).Length });
            }
            catch (Exception e) { failed = true; report.Add(new { voice.Id, error = e.Message }); }
        }
        File.WriteAllText(Path.Combine(folder, "samples.json"), System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return failed || report.Count == 0 ? 1 : 0;
    }

    // Silent render (files only, no audio device) of the Edge online and Chatterbox voices with timings; sends text to Microsoft for Edge voices.
    private static int VoiceRender(string root, string folder, string text, string? only)
    {
        Directory.CreateDirectory(folder);
        using var engine = new VoiceEngine(root);
        var report = new List<object>();
        var failed = false;
        foreach (var voice in engine.EdgeVoices().Where(v => only == null || v.Id.Contains(only, StringComparison.OrdinalIgnoreCase)))
        {
            var path = Path.Combine(folder, voice.ShortName + ".mp3");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                engine.RenderEdgeAsync(voice, text, 0.95, path, CancellationToken.None).GetAwaiter().GetResult();
                using var reader = new NAudio.Wave.Mp3FileReader(path);
                report.Add(new { voice.Id, path, seconds = Math.Round(reader.TotalTime.TotalSeconds, 2), latencySeconds = Math.Round(clock.Elapsed.TotalSeconds, 2) });
            }
            catch (Exception e) { failed = true; report.Add(new { voice.Id, error = e.Message }); }
        }
        foreach (var voice in engine.ChatterboxVoices().Where(v => only == null || v.Id.Contains(only, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var chunks = engine.RenderChatterboxAsync(voice, text, folder, CancellationToken.None).GetAwaiter().GetResult();
                report.Add(new { voice.Id, totalSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2), firstAudioAfterReadySeconds = chunks.Count > 0 ? Math.Round(chunks[0].Elapsed, 2) : 0, audioSeconds = Math.Round(chunks.Sum(c => c.Seconds), 2), sentences = chunks.Count });
            }
            catch (Exception e) { failed = true; report.Add(new { voice.Id, error = e.Message }); }
        }
        File.WriteAllText(Path.Combine(folder, "render.json"), System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return failed || report.Count == 0 ? 1 : 0;
    }

    /// <summary>Runs a headless diagnostic mode (--self-test, --voice-*, --speech-check, etc.) if requested, otherwise enforces a single instance and runs <see cref="MainForm"/> on the STA thread. Returns the process exit code.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var root = FindRoot(args);
        Directory.CreateDirectory(Path.Combine(root, "data"));
        if (args.Contains("--self-test")) return SelfTests.Run(root);
        if (args.Contains("--meeting-probe"))
        {
            var sticky = false;
            if (args.Contains("--force-ui"))
            {
                // Diagnostic: read the Teams windows even without a call, to show what UI Automation can see.
                var hits = new List<string>();
                var seen = MeetingMonitor.ScanTeamsWindows(hits, out var stopped, out var note);
                Console.WriteLine($"examined={seen} hits=[{string.Join(" | ", hits)}] stopped={stopped} note={note}");
                return 0;
            }
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(MeetingMonitor.Probe(ref sticky), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        if (args.Contains("--voice-check")) return VoiceCheck(root);
        if (Array.IndexOf(args, "--voice-render") is var render and >= 0 && render + 1 < args.Length)
            return VoiceRender(root, Path.GetFullPath(args[render + 1]), render + 2 < args.Length ? args[render + 2] : SampleText, render + 3 < args.Length ? args[render + 3] : null);
        if (Array.IndexOf(args, "--voice-samples") is var samples and >= 0 && samples + 1 < args.Length) return VoiceSamples(root, Path.GetFullPath(args[samples + 1]), samples + 2 < args.Length ? args[samples + 2] : SampleText);
        if (args.Contains("--speech-check")) return SpeechChecks.RunAsync(root, args).GetAwaiter().GetResult();
        if (args.Contains("--prune-sessions")) return SessionPrune.RunCommand(root, args);
        if (args.Contains("--memory-report")) return MemoryReport.RunCommand(root, args);
        EditionInfo edition;
        try { edition = Edition.Init(root, args); }
        catch (InvalidOperationException e) { MessageBox.Show(e.Message, "myDot"); return 1; }
        using var mutex = new Mutex(true, edition.Mutex, out var created);
        if (!created)
        {
            if (SingleInstanceActivation.ShowExistingAsync().GetAwaiter().GetResult()) return 0;
            MessageBox.Show("myDot is running but did not respond to the reopen request. Its taskbar button can also open the window.", "myDot");
            return 1;
        }
        // A new edition that boots Private starts with the microphone closed; an existing user choice is never overwritten.
        var listeningFile = Path.Combine(root, "data", "listening-settings.json");
        if (edition.StartListeningPrivate && !File.Exists(listeningFile)) new ListeningSettings { Privacy = true }.Save(listeningFile);
        var staleAudio = Path.Combine(root, "data", "recording.wav");
        if (File.Exists(staleAudio)) File.Delete(staleAudio);
        ApplicationConfiguration.Initialize();
        var form = new MainForm(root, args.Contains("--tray"), args.Contains("--startup"));
        _ = form.Handle;
        using var activation = new SingleInstanceActivation(form.Reveal);
        Application.ThreadException += (_, e) =>
        {
            form.EmergencyCloseMicrophone();
            MessageBox.Show(e.Exception.Message, "myDot");
        };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => form.EmergencyCloseMicrophone();
        Application.Run(form);
        return 0;
    }

    private static string FindRoot(string[] args)
    {
        var index = Array.IndexOf(args, "--root");
        if (index >= 0 && index + 1 < args.Length) return Path.GetFullPath(args[index + 1]);
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "package.json")) &&
                File.Exists(Path.Combine(directory.FullName, "runtime", "host.mjs"))) return directory.FullName;
        throw new DirectoryNotFoundException("Cannot locate the myDot project. Pass --root with its folder.");
    }

}
