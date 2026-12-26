// Local private-information filter: settings, model files, lazy load and idle unload, timeout, placeholder replacement and the screenshot detector.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyDot;

/// <summary>Whether the private-information filter is switched off, ready to load, loading, loaded (active) or failed on its last use.</summary>
internal enum PrivacyStatus { Off, Ready, Loading, Active, Failed }

/// <summary>Result of cleaning one text: the text to send, how many private items were replaced, and a failure reason (then the text is the unchanged original and was NOT checked).</summary>
internal sealed record PrivacyResult(string Text, int Replaced, string? Failure);

// The on/off switch (data/privacy-settings.json); on by default.
internal static class PrivacySettings
{
    private static string PathFor(string root) => Path.Combine(root, "data", "privacy-settings.json");

    /// <summary>True unless the switch was turned off; also true when the file is missing or unreadable.</summary>
    public static bool Enabled(string root)
    {
        try
        {
            if (!File.Exists(PathFor(root))) return true;
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            return !(json.RootElement.TryGetProperty("enabled", out var value) && value.ValueKind == JsonValueKind.False);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Persists the switch.</summary>
    public static void SetEnabled(string root, bool enabled) =>
        ConversationStore.Save(PathFor(root), new Dictionary<string, object> { ["enabled"] = enabled });
}

// When the model stays in memory: it is about 0.7 GB, so it is released after an idle period and reloaded on the next use.
internal static class PrivacyResidency
{
    /// <summary>Minutes of no use after which a loaded model is unloaded.</summary>
    public const int IdleMinutes = 10;

    /// <summary>True when the model is loaded, nothing is running, and it was last used at least <see cref="IdleMinutes"/> ago.</summary>
    public static bool ShouldUnload(bool loaded, bool busy, DateTimeOffset lastUsed, DateTimeOffset now) =>
        loaded && !busy && now - lastUsed >= TimeSpan.FromMinutes(IdleMinutes);
}

/// <summary>One finished privacy check: when, where the text came from (typed, dictation, listening, attachment, screenshot), how many spans were replaced and whether it failed. Holds no text.</summary>
internal sealed record PrivacyCheck(DateTimeOffset At, string Source, int Replaced, bool Failed);

/// <summary>
/// Cleans text on this laptop before it goes to the off-hardware model: the GLiNER PII model finds private items and each is replaced by a placeholder such as [EMAIL].
/// It never throws to callers: a failed load, crash or timeout comes back as <see cref="PrivacyResult.Failure"/> so the app can hold the message and let the user send it as-is.
/// </summary>
internal sealed class PrivacyFilter : IDisposable
{
    // Model files are pinned to one revision of knowledgator/gliner-pii-base-v1.0 (Apache-2.0) and checked by size and SHA-256.
    private const string Revision = "5401231a6168725c3e8c7255a8992d6160db4f3d";
    private static readonly (string Remote, string Local, long Size, string Sha256)[] Files =
    {
        ("onnx/model_quint8.onnx", "model_quint8.onnx", 196757174, "0514C8FD86D0513CE5351A3267F132B57D5BCD8F99A90D43CDE1228092881D19"),
        ("tokenizer.json", "tokenizer.json", 8649232, "EE028763434D18611C1C36356EA1D050E90A9FA94EDE57FAC48B39F85F818AD1")
    };
    private static readonly string[] TextExtensions = [".txt", ".md", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".log", ".ini", ".cfg"];
    private const int MaxFileChars = 1_000_000;

    private readonly string root;
    private readonly string modelDirectory;
    private readonly TimeSpan loadTimeout, checkTimeout;
    private readonly Func<ISpanFinder>? testLoader;
    private readonly object gate = new();
    private ISpanFinder? model;
    private volatile bool busy, loading;
    private DateTimeOffset lastUsed = DateTimeOffset.UtcNow;
    private string? lastFailure;

    /// <summary>Raised (on any thread) when <see cref="Status"/> may have changed.</summary>
    public event Action? StatusChanged;
    /// <summary>Raised (on any thread) after each check with its time, source and counts only; never the text or the replaced values.</summary>
    public event Action<PrivacyCheck>? CheckCompleted;
    /// <summary>True while the model is checking a text.</summary>
    public bool Busy => busy;

    /// <summary>True when the Settings switch is on.</summary>
    public bool Enabled { get; private set; }
    /// <summary>The reason of the last failure, or null when the last use worked.</summary>
    public string? LastFailure => lastFailure;
    /// <summary>Where the model files live (data\models\gliner under the root).</summary>
    public string ModelDirectory => modelDirectory;

    /// <summary>Reads the switch from data\privacy-settings.json. The timeouts default to 2 minutes to load (including a first download) and 30 seconds to check one text; <paramref name="testLoader"/> replaces the model loader in self-tests.</summary>
    public PrivacyFilter(string root, TimeSpan? loadTimeout = null, TimeSpan? checkTimeout = null, Func<ISpanFinder>? testLoader = null)
    {
        this.root = root;
        this.testLoader = testLoader;
        modelDirectory = Path.Combine(root, "data", "models", "gliner");
        this.loadTimeout = loadTimeout ?? TimeSpan.FromMinutes(2);
        this.checkTimeout = checkTimeout ?? TimeSpan.FromSeconds(30);
        Enabled = PrivacySettings.Enabled(root);
    }

    /// <summary>Current status shown by the indicator.</summary>
    public PrivacyStatus Status => !Enabled ? PrivacyStatus.Off : loading ? PrivacyStatus.Loading : model is { IsAlive: true } ? PrivacyStatus.Active : lastFailure != null ? PrivacyStatus.Failed : PrivacyStatus.Ready;

    /// <summary>Saves the switch; turning it off also unloads the model.</summary>
    public void SetEnabled(bool enabled)
    {
        PrivacySettings.SetEnabled(root, enabled);
        Enabled = enabled;
        if (!enabled) Unload("switched off");
        StatusChanged?.Invoke();
    }

    /// <summary>Replaces each private item in <paramref name="text"/> with a placeholder. Returns the text unchanged when the filter is off or the text is blank.</summary>
    public async Task<PrivacyResult> CleanAsync(string text, string source = "text")
    {
        if (!Enabled || string.IsNullOrWhiteSpace(text)) return new PrivacyResult(text, 0, null);
        try
        {
            var spans = await FindAsync(text);
            CheckCompleted?.Invoke(new PrivacyCheck(DateTimeOffset.Now, source, spans.Count, false));
            return new PrivacyResult(Replace(text, spans), spans.Count, null);
        }
        catch (Exception e)
        {
            var failure = Fail(e);
            CheckCompleted?.Invoke(new PrivacyCheck(DateTimeOffset.Now, source, 0, true));
            return new PrivacyResult(text, 0, failure);
        }
    }

    /// <summary>Cleans a plain-text attachment in place (only when something was replaced). Files with other extensions are not checked and return no failure; files over 1 million characters fail.</summary>
    public async Task<PrivacyResult> CleanFileAsync(string path)
    {
        if (!Enabled || !TextExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) return new PrivacyResult("", 0, null);
        try
        {
            var text = await File.ReadAllTextAsync(path);
            if (text.Length > MaxFileChars) return new PrivacyResult(text, 0, Fail(new InvalidDataException("The file is too large to check (over 1 million characters).")));
            var result = await CleanAsync(text, "attachment");
            if (result.Failure == null && result.Replaced > 0) await File.WriteAllTextAsync(path, result.Text, new UTF8Encoding(false));
            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new PrivacyResult("", 0, Fail(e)); }
    }

    /// <summary>Finds private spans for the screenshot detector (synchronous; call off the UI thread). Throws when the model cannot load or run.</summary>
    public IReadOnlyList<PrivateSpan> Find(string text)
    {
        try
        {
            var spans = FindAsync(text).GetAwaiter().GetResult();
            CheckCompleted?.Invoke(new PrivacyCheck(DateTimeOffset.Now, "screenshot", spans.Count, false));
            return spans;
        }
        catch (Exception e) { Fail(e); CheckCompleted?.Invoke(new PrivacyCheck(DateTimeOffset.Now, "screenshot", 0, true)); throw; }
    }

    /// <summary>Unloads the model when <see cref="PrivacyResidency"/> says it has been idle long enough.</summary>
    public void UnloadIfIdle(DateTimeOffset now)
    {
        if (PrivacyResidency.ShouldUnload(model != null, busy, lastUsed, now)) Unload("idle");
    }

    /// <summary>Unloads the model and its memory.</summary>
    public void Unload(string reason)
    {
        lock (gate)
        {
            if (model == null) return;
            model.Dispose(); model = null;
        }
        Telemetry.Current?.Event("model-unload", ("model", "gliner-pii"), ("reason", reason));
        StatusChanged?.Invoke();
    }

    /// <summary>Unloads the model for good.</summary>
    public void Dispose() => Unload("exit");

    // Replaces spans right to left so earlier offsets stay valid.
    internal static string Replace(string text, IReadOnlyList<PrivateSpan> spans)
    {
        var sb = new StringBuilder(text);
        foreach (var span in spans.OrderByDescending(s => s.Start))
        {
            var placeholder = GlinerModel.Labels.First(l => l.Label == span.Label).Placeholder;
            sb.Remove(span.Start, span.Length).Insert(span.Start, placeholder);
        }
        return sb.ToString();
    }

    private string Fail(Exception e)
    {
        lastFailure = e is TimeoutException ? e.Message : $"{e.GetType().Name}: {e.Message}";
        Telemetry.Current?.Event("model-load", ("model", "gliner-pii"), ("ok", false), ("error", lastFailure));
        StatusChanged?.Invoke();
        return lastFailure;
    }

    private async Task<IReadOnlyList<PrivateSpan>> FindAsync(string text)
    {
        ISpanFinder loaded;
        try { loaded = await Task.Run(Load).WaitAsync(loadTimeout); }
        catch (TimeoutException) { throw new TimeoutException($"The privacy model did not load within {loadTimeout.TotalSeconds:0} seconds."); }
        var work = Task.Run(() => { lock (gate) { busy = true; StatusChanged?.Invoke(); try { return loaded.Find(text); } finally { busy = false; lastUsed = DateTimeOffset.UtcNow; StatusChanged?.Invoke(); } } });
        try
        {
            var spans = await work.WaitAsync(checkTimeout);
            lastFailure = null;
            StatusChanged?.Invoke();
            return spans;
        }
        catch (TimeoutException)
        {
            loaded.Cancel();
            _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException($"The privacy check did not finish within {checkTimeout.TotalSeconds:0} seconds.");
        }
    }

    // Loads the model (downloading the pinned files first when missing) and returns it; later calls reuse the loaded one.
    private ISpanFinder Load()
    {
        lock (gate)
        {
            if (model is { IsAlive: true }) return model;
            // A helper that crashed or was killed is replaced by a fresh one.
            model?.Dispose(); model = null;
            loading = true; StatusChanged?.Invoke();
            var watch = Stopwatch.StartNew();
            try
            {
                if (testLoader != null) model = testLoader();
                else
                {
                    EnsureFiles();
                    model = new GlinerProcess(Path.Combine(modelDirectory, Files[0].Local), Path.Combine(modelDirectory, Files[1].Local), loadTimeout);
                }
                Telemetry.Current?.Event("model-load", ("model", "gliner-pii"), ("ok", true), ("seconds", Math.Round(watch.Elapsed.TotalSeconds, 1)),
                    ("helperMB", Math.Round(model.PrivateBytes / 1048576.0, 1)));
                return model;
            }
            finally { loading = false; StatusChanged?.Invoke(); }
        }
    }

    private void EnsureFiles()
    {
        Directory.CreateDirectory(modelDirectory);
        foreach (var (remote, local, size, sha) in Files)
        {
            var path = Path.Combine(modelDirectory, local);
            if (File.Exists(path) && new FileInfo(path).Length == size && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).Equals(sha, StringComparison.OrdinalIgnoreCase)) continue;
            var partial = path + $".{Environment.ProcessId}.part";
            try
            {
                using var client = new HttpClient { Timeout = loadTimeout };
                using var response = client.GetAsync($"https://huggingface.co/knowledgator/gliner-pii-base-v1.0/resolve/{Revision}/{remote}", HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                response.EnsureSuccessStatusCode();
                using (var input = response.Content.ReadAsStream())
                using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                if (new FileInfo(partial).Length != size || !Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(partial))).Equals(sha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"The downloaded {local} failed its size or SHA-256 check.");
                File.Move(partial, path, true);
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
    }
}

/// <summary>Screenshot detector: sends the OCR text to the local model and blacks out the boxes of the words it marks as private. If the filter is off or fails it returns nothing and records <see cref="LastFailure"/>.</summary>
internal sealed class PrivacyRegionDetector(PrivacyFilter filter) : IRegionDetector
{
    private const int Margin = 3;

    /// <inheritdoc />
    public string Name => "private-info-model";
    /// <summary>The failure of the latest <see cref="Detect"/> call, or null when it worked.</summary>
    public string? LastFailure { get; private set; }

    /// <inheritdoc />
    public IReadOnlyList<RedactionRegion> Detect(System.Drawing.Bitmap image, IReadOnlyList<OcrLine> lines)
    {
        LastFailure = null;
        if (!filter.Enabled) return [];
        var text = new StringBuilder();
        var starts = new List<(int Line, int Word, int Start)>();
        for (var l = 0; l < lines.Count; l++)
        {
            for (var w = 0; w < lines[l].Words.Count; w++)
            {
                if (text.Length > 0) text.Append(w == 0 ? '\n' : ' ');
                starts.Add((l, w, text.Length));
                text.Append(lines[l].Words[w].Text);
            }
        }
        if (text.Length == 0) return [];
        IReadOnlyList<PrivateSpan> spans;
        try { spans = filter.Find(text.ToString()); }
        catch (Exception e) { LastFailure = filter.LastFailure ?? e.Message; return []; }
        var regions = new List<RedactionRegion>();
        foreach (var span in spans)
            foreach (var (l, w, start) in starts)
            {
                var word = lines[l].Words[w];
                if (start < span.Start + span.Length && span.Start < start + word.Text.Length)
                    regions.Add(new RedactionRegion(System.Drawing.Rectangle.Inflate(word.Box, Margin, Margin), span.Label));
            }
        return regions;
    }
}
