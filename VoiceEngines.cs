using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace MyDot;

internal sealed record EdgeVoice(string Id, string Name, string Language, bool Male, string ShortName);

// Microsoft Edge Read Aloud neural voices through the community edge-tts package (unofficial, no key).
// Used ONLY for spoken replies; the reply text is the only thing sent. Python lives in data\tts\edge-venv.
internal static class EdgeCatalog
{
    public const string Prefix = "edge:";
    public const string OnlineTag = "Online (sends reply text to Microsoft)";

    private static readonly EdgeVoice[] Known =
    {
        Make("en-US-AriaNeural", "Aria", "US female, expressive", "en-US", false),
        Make("en-US-JennyNeural", "Jenny", "US female, friendly", "en-US", false),
        Make("en-US-AvaNeural", "Ava", "US female, warm", "en-US", false),
        Make("en-GB-SoniaNeural", "Sonia", "British female", "en-GB", false),
        Make("en-US-GuyNeural", "Guy", "US male", "en-US", true),
        Make("en-US-AndrewNeural", "Andrew", "US male, warm", "en-US", true),
    };

    private static EdgeVoice Make(string shortName, string first, string description, string language, bool male) =>
        new(Prefix + shortName, $"{first} - {description} ({OnlineTag})", language, male, shortName);

    public static bool IsOnline(string id) => id.StartsWith(Prefix, StringComparison.Ordinal);
    public static string PythonPath(string root) => Path.Combine(root, "data", "tts", "edge-venv", "Scripts", "python.exe");
    public static string ScriptPath(string root) => Path.Combine(root, "runtime", "edge_tts_speak.py");

    public static IReadOnlyList<EdgeVoice> Discover(string root) =>
        File.Exists(PythonPath(root)) && File.Exists(ScriptPath(root)) ? Known : Array.Empty<EdgeVoice>();

    public static IReadOnlyList<string> Arguments(string root, EdgeVoice voice, double speed, string outFile) => new[]
    {
        ScriptPath(root), "--voice", voice.ShortName, "--rate",
        Math.Clamp((int)Math.Round((speed - 1.0) * 100), -50, 100).ToString(System.Globalization.CultureInfo.InvariantCulture), "--out", outFile,
    };

    // Turns the helper script's exit code and "KIND: message" stderr line into a clear message.
    public static string Classify(int exitCode, string stderr)
    {
        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        var detail = colon > 0 && line[..colon] is "OFFLINE" or "REJECTED" or "FAILED" ? line[(colon + 2)..] : line;
        return exitCode switch
        {
            2 => detail.Length > 0 ? detail : "Could not reach the Microsoft online voice service (offline or blocked).",
            3 => (detail.Length > 0 ? detail : "Microsoft refused the request.") + " The unofficial Edge voice service may have changed; local voices are used instead.",
            _ => detail.Length > 0 ? $"The Edge voice helper failed: {detail}" : $"The Edge voice helper failed (exit {exitCode}).",
        };
    }
}

internal sealed record ChatterboxVoice(string Id, string Name, string Language, bool Male, double Exaggeration, double Cfg);

// Chatterbox (Resemble AI, MIT): local GPU expressive TTS in data\tts\venv, served by runtime\expressive_tts_server.py on demand.
internal static class ExpressiveCatalog
{
    public const string Prefix = "chatterbox:";

    private static readonly ChatterboxVoice[] Known =
    {
        new(Prefix + "natural", "Chatterbox Natural - local expressive neural, needs ~45 s to warm up first (GPU)", "en-US", false, 0.5, 0.5),
        new(Prefix + "animated", "Chatterbox Animated - local, more emotional delivery, needs ~45 s to warm up first (GPU)", "en-US", false, 0.8, 0.3),
    };

    public static string PythonPath(string root) => Path.Combine(root, "data", "tts", "venv", "Scripts", "python.exe");
    public static string ScriptPath(string root) => Path.Combine(root, "runtime", "expressive_tts_server.py");
    public static string HfHome(string root) => Path.Combine(root, "data", "tts", "hf");

    public static bool ModelPresent(string root)
    {
        var snapshots = Path.Combine(HfHome(root), "hub", "models--ResembleAI--chatterbox", "snapshots");
        return Directory.Exists(snapshots) && Directory.EnumerateDirectories(snapshots).Any(d => File.Exists(Path.Combine(d, "t3_cfg.safetensors")) && File.Exists(Path.Combine(d, "s3gen.safetensors")));
    }

    public static IReadOnlyList<ChatterboxVoice> Discover(string root) =>
        File.Exists(PythonPath(root)) && File.Exists(ScriptPath(root)) && ModelPresent(root) ? Known : Array.Empty<ChatterboxVoice>();
}

// Long-lived Chatterbox process so the model stays warm; started on demand, stopped after idle and on exit.
internal sealed class ExpressiveServer : IDisposable
{
    private readonly string root;
    private readonly object gate = new();
    private readonly Dictionary<string, Channel<JsonElement>> requests = new();
    private readonly StringBuilder errors = new();
    private Process? process;
    private TaskCompletionSource ready = NewReady();
    private DateTime lastUse = DateTime.UtcNow;
    private readonly System.Threading.Timer idle;
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);

    public ExpressiveServer(string root)
    {
        this.root = root;
        idle = new System.Threading.Timer(_ => StopIfIdle(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private static TaskCompletionSource NewReady() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsReady { get { lock (gate) return process is { HasExited: false } && ready.Task.IsCompletedSuccessfully; } }

    public void EnsureStarted()
    {
        lock (gate)
        {
            lastUse = DateTime.UtcNow;
            if (process is { HasExited: false }) return;
            ready = NewReady();
            errors.Clear();
            var info = new ProcessStartInfo(ExpressiveCatalog.PythonPath(root))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            info.ArgumentList.Add(ExpressiveCatalog.ScriptPath(root));
            info.Environment["HF_HOME"] = ExpressiveCatalog.HfHome(root);
            info.Environment["HF_HUB_OFFLINE"] = "1";
            info.Environment["PYTHONUNBUFFERED"] = "1";
            info.Environment["PYTHONIOENCODING"] = "utf-8";
            var started = Process.Start(info) ?? throw new InvalidOperationException("The expressive voice engine could not start.");
            process = started;
            _ = Task.Run(() => ReadOutput(started));
            _ = Task.Run(() => ReadErrors(started));
        }
    }

    private void ReadErrors(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardError.ReadLine()) != null)
                lock (gate) { errors.AppendLine(line); if (errors.Length > 4000) errors.Remove(0, errors.Length - 3000); }
        }
        catch (Exception) { /* process ended */ }
    }

    private string ErrorTail() { lock (gate) { var t = errors.ToString().Trim(); return t.Length <= 300 ? t : t[^300..]; } }

    private void ReadOutput(Process p)
    {
        try
        {
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                JsonElement message;
                try { message = JsonDocument.Parse(line).RootElement.Clone(); } catch (JsonException) { continue; }
                var kind = message.TryGetProperty("event", out var e) ? e.GetString() : null;
                if (kind == "ready") { lock (gate) ready.TrySetResult(); continue; }
                var id = message.TryGetProperty("id", out var i) ? i.GetString() : null;
                Channel<JsonElement>? channel = null;
                lock (gate) if (id != null) requests.TryGetValue(id, out channel);
                channel?.Writer.TryWrite(message);
            }
        }
        catch (Exception) { /* process ended */ }
        var failure = new InvalidOperationException($"The expressive voice engine stopped. {ErrorTail()}".Trim());
        List<Channel<JsonElement>> pending;
        lock (gate)
        {
            if (process == null || ReferenceEquals(process, p)) ready.TrySetException(failure);
            pending = requests.Values.ToList();
            if (ReferenceEquals(process, p)) process = null;
        }
        foreach (var channel in pending) channel.Writer.TryComplete(failure);
    }

    public async Task WaitReadyAsync(TimeSpan timeout, CancellationToken token)
    {
        Task wait;
        lock (gate) wait = ready.Task;
        await wait.WaitAsync(timeout, token).ConfigureAwait(false);
    }

    private void Send(object message)
    {
        Process? p; lock (gate) p = process;
        if (p == null || p.HasExited) return;
        try { lock (p) { p.StandardInput.WriteLine(JsonSerializer.Serialize(message)); p.StandardInput.Flush(); } }
        catch (Exception) { /* engine is going away */ }
    }

    // Yields one WAV path per sentence as soon as it is ready. A stalled engine raises TimeoutException.
    public async IAsyncEnumerable<string> SynthesizeAsync(string text, double exaggeration, double cfg, TimeSpan chunkTimeout, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        var prefix = Path.Combine(Path.GetTempPath(), $"myDot-cb-{id}");
        var channel = Channel.CreateUnbounded<JsonElement>();
        lock (gate) { requests[id] = channel; lastUse = DateTime.UtcNow; }
        var finished = false;
        using var cancel = token.Register(() => Send(new { cancel = id }));
        try
        {
            Send(new { id, text, exaggeration, cfg, outPrefix = prefix });
            while (true)
            {
                JsonElement message;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(chunkTimeout);
                    try
                    {
                        if (!await channel.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false)) { finished = true; yield break; }
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("The expressive voice engine stopped responding."); }
                    channel.Reader.TryRead(out message);
                }
                var kind = message.GetProperty("event").GetString();
                if (kind == "done") { finished = true; yield break; }
                if (kind == "error") { finished = true; throw new InvalidOperationException(message.GetProperty("message").GetString()); }
                if (kind == "chunk") { lastUse = DateTime.UtcNow; yield return message.GetProperty("path").GetString()!; }
            }
        }
        finally
        {
            if (!finished) Send(new { cancel = id });
            lock (gate) requests.Remove(id);
            try { foreach (var f in Directory.EnumerateFiles(Path.GetTempPath(), $"myDot-cb-{id}-*.wav")) File.Delete(f); } catch (Exception) { /* temp files */ }
        }
    }

    private void StopIfIdle()
    {
        bool stop;
        lock (gate) stop = process is { HasExited: false } && requests.Count == 0 && DateTime.UtcNow - lastUse > IdleLimit;
        if (stop) Shutdown();
    }

    public void Shutdown()
    {
        Process? p;
        lock (gate) { p = process; process = null; ready = NewReady(); }
        if (p == null) return;
        try { p.StandardInput.WriteLine("{\"exit\":true}"); p.StandardInput.Flush(); } catch (Exception) { }
        try { if (!p.WaitForExit(2000)) p.Kill(true); } catch (Exception) { }
        try { p.Dispose(); } catch (Exception) { }
    }

    public void Dispose() { idle.Dispose(); Shutdown(); }
}
