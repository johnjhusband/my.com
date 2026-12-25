using System.Text.Json;

namespace MyDot;

// Persistent conversation history and composer (draft + pending requests), stored as JSON under the app's data folder.
/// <summary>One stored conversation message.</summary>
internal sealed record ConversationEntry(string Id, string Who, string Text, DateTimeOffset Timestamp);
/// <summary>A request queued for sending, optionally with pasted attachments.</summary>
internal sealed record PendingRequest(string Id, string Text, List<PasteItem>? Attachments = null);
/// <summary>Persisted request-box state: unsent draft, queued requests, and ids of voice-heard requests (capped at 300).</summary>
internal sealed class ComposerState
{
    public string Draft { get; set; } = "";
    public List<PendingRequest> Pending { get; set; } = new();
    public List<string> HeardIds { get; set; } = new();
}

/// <summary>Loads and saves conversation.json and composer.json; writes are scheduled on a background writer.</summary>
internal sealed class ConversationStore
{
    private readonly string historyPath, composerPath;
    public List<ConversationEntry> Entries { get; }
    public ComposerState Composer { get; }
    private readonly HashSet<string> ids;
    // Disk writes (with fsync) never run on the UI thread; the latest snapshot per file wins.
    internal static readonly CoalescedWriter Writer = new();
    /// <summary>Total characters across all entries.</summary>
    public long TotalChars { get; private set; }

    /// <summary>Loads both files from the data folder under <paramref name="root"/> (creating it); throws IOException if a file deserializes to null.</summary>
    public ConversationStore(string root)
    {
        Writer.Flush();
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        historyPath = Path.Combine(data, "conversation.json");
        composerPath = Path.Combine(data, "composer.json");
        Entries = File.Exists(historyPath)
            ? JsonSerializer.Deserialize<List<ConversationEntry>>(File.ReadAllText(historyPath)) ?? throw new IOException("Invalid conversation store.")
            : new();
        Composer = File.Exists(composerPath)
            ? JsonSerializer.Deserialize<ComposerState>(File.ReadAllText(composerPath)) ?? throw new IOException("Invalid composer store.")
            : new();
        ids = Entries.Select(e => e.Id).ToHashSet();
        TotalChars = Entries.Sum(e => (long)e.Text.Length);
    }
    /// <summary>Appends an entry and schedules a background save; returns false (and does nothing) if the id already exists.</summary>
    public bool Add(string who, string text, string? id = null, DateTimeOffset? timestamp = null)
    {
        id ??= Guid.NewGuid().ToString();
        if (!ids.Add(id)) return false;
        Entries.Add(new(id, who, text, timestamp ?? DateTimeOffset.Now));
        TotalChars += text.Length;
        var snapshot = Entries.ToArray();
        var path = historyPath;
        Writer.Schedule(path, () => SaveBytes(path, JsonSerializer.SerializeToUtf8Bytes(snapshot)));
        return true;
    }
    /// <summary>Queues a request, clears the draft and saves the composer durably before returning.</summary>
    public PendingRequest Queue(string text, List<PasteItem>? attachments = null)
    {
        var pending = new PendingRequest(Guid.NewGuid().ToString(), text, attachments is { Count: > 0 } ? attachments : null);
        Composer.Pending.Add(pending);
        Composer.Draft = "";
        SaveComposer(true);
        return pending;
    }
    // A request heard through the wake word: queued exactly like typed text, remembered so the Conversation tab can mark it "heard".
    public PendingRequest QueueHeard(string text)
    {
        var pending = Queue(text);
        Composer.HeardIds.Add($"request:{pending.Id}");
        if (Composer.HeardIds.Count > 300) Composer.HeardIds.RemoveRange(0, Composer.HeardIds.Count - 300);
        SaveComposer(true);
        return pending;
    }
    /// <summary>Records that the request was delivered: adds it to the history as "You" and removes it from the pending queue.</summary>
    public void Acknowledge(string id, string text, DateTimeOffset timestamp)
    {
        Add("You", text, $"request:{id}", timestamp);
        Composer.Pending.RemoveAll(p => p.Id == id);
        SaveComposer(true);
    }
    /// <summary>Stores the draft text; the save is not flushed to disk synchronously.</summary>
    public void SaveDraft(string text) { Composer.Draft = text; SaveComposer(false); }
    // Pending requests must be durable before they are sent, so those saves wait; drafts do not.
    private void SaveComposer(bool durable)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Composer);
        var path = composerPath;
        Writer.Schedule(path, () => SaveBytes(path, bytes));
        if (durable) Writer.Flush();
    }
    /// <summary>Serializes the value to JSON and writes it atomically and synchronously.</summary>
    internal static void Save<T>(string path, T value) => SaveBytes(path, JsonSerializer.SerializeToUtf8Bytes(value));
    /// <summary>Writes bytes to a temp file with fsync, then moves it over the target so readers never see a partial file.</summary>
    internal static void SaveBytes(string path, byte[] bytes)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}

// Single background writer that keeps only the newest pending write per path.
internal sealed class CoalescedWriter
{
    private readonly object gate = new();
    private readonly Dictionary<string, Action> latest = new();
    private bool running;
    /// <summary>Replaces any pending write for the path and starts the background drain if idle.</summary>
    public void Schedule(string path, Action write)
    {
        lock (gate)
        {
            latest[path] = write;
            if (running) return;
            running = true;
        }
        ThreadPool.QueueUserWorkItem(_ => Drain());
    }
    private void Drain()
    {
        while (true)
        {
            Action write;
            lock (gate)
            {
                if (latest.Count == 0) { running = false; Monitor.PulseAll(gate); return; }
                var key = latest.Keys.First();
                write = latest[key]; latest.Remove(key);
            }
            try { write(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    /// <summary>Blocks until all scheduled writes have completed.</summary>
    public void Flush() { lock (gate) while (running || latest.Count > 0) Monitor.Wait(gate, 100); }
}
