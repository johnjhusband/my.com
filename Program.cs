namespace MyDot;

// Application entry point: command-line diagnostics modes, single-instance guard and the main window startup.
/// <summary>Process entry point and diagnostic command-line modes.</summary>
internal static class Program
{
    /// <summary>Runs a headless diagnostic mode (--self-test, --speech-check, --prune-sessions, --memory-report, or the internal --privacy-helper model process) if requested, otherwise enforces a single instance and runs <see cref="MainForm"/> on the STA thread. Returns the process exit code.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--privacy-helper")) return PrivacyHelper.Run(args);
        var root = FindRoot(args);
        Directory.CreateDirectory(Path.Combine(root, "data"));
        if (args.Contains("--self-test")) return SelfTests.Run(root);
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
