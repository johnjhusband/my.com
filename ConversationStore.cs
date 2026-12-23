using System.Text.Json;

namespace MyDot;

internal sealed record ConversationEntry(string Id, string Who, string Text, DateTimeOffset Timestamp);
internal sealed record PendingRequest(string Id, string Text, List<PasteItem>? Attachments = null);
internal sealed class ComposerState
{
    public string Draft { get; set; } = "";
    public List<PendingRequest> Pending { get; set; } = new();
    public List<string> HeardIds { get; set; } = new();
}

internal sealed class ConversationStore
{
    private readonly string historyPath, composerPath;
    public List<ConversationEntry> Entries { get; }
    public ComposerState Composer { get; }
    private readonly HashSet<string> ids;
    // Disk writes (with fsync) never run on the UI thread; the latest snapshot per file wins.
    internal static readonly CoalescedWriter Writer = new();
    public long TotalChars { get; private set; }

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
    public void Acknowledge(string id, string text, DateTimeOffset timestamp)
    {
        Add("You", text, $"request:{id}", timestamp);
        Composer.Pending.RemoveAll(p => p.Id == id);
        SaveComposer(true);
    }
    public void SaveDraft(string text) { Composer.Draft = text; SaveComposer(false); }
    // Pending requests must be durable before they are sent, so those saves wait; drafts do not.
    private void SaveComposer(bool durable)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Composer);
        var path = composerPath;
        Writer.Schedule(path, () => SaveBytes(path, bytes));
        if (durable) Writer.Flush();
    }
    internal static void Save<T>(string path, T value) => SaveBytes(path, JsonSerializer.SerializeToUtf8Bytes(value));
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
    public void Flush() { lock (gate) while (running || latest.Count > 0) Monitor.Wait(gate, 100); }
}
