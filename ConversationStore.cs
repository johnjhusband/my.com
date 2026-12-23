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

    public ConversationStore(string root)
    {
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
    }
    public bool Add(string who, string text, string? id = null, DateTimeOffset? timestamp = null)
    {
        id ??= Guid.NewGuid().ToString();
        if (!ids.Add(id)) return false;
        Entries.Add(new(id, who, text, timestamp ?? DateTimeOffset.Now));
        Save(historyPath, Entries);
        return true;
    }
    public PendingRequest Queue(string text, List<PasteItem>? attachments = null)
    {
        var pending = new PendingRequest(Guid.NewGuid().ToString(), text, attachments is { Count: > 0 } ? attachments : null);
        Composer.Pending.Add(pending);
        Composer.Draft = "";
        SaveComposer();
        return pending;
    }
    // A request heard through the wake word: queued exactly like typed text, remembered so the Conversation tab can mark it "heard".
    public PendingRequest QueueHeard(string text)
    {
        var pending = Queue(text);
        Composer.HeardIds.Add($"request:{pending.Id}");
        if (Composer.HeardIds.Count > 300) Composer.HeardIds.RemoveRange(0, Composer.HeardIds.Count - 300);
        SaveComposer();
        return pending;
    }
    public void Acknowledge(string id, string text, DateTimeOffset timestamp)
    {
        Add("You", text, $"request:{id}", timestamp);
        Composer.Pending.RemoveAll(p => p.Id == id);
        SaveComposer();
    }
    public void SaveDraft(string text) { Composer.Draft = text; SaveComposer(); }
    private void SaveComposer() => Save(composerPath, Composer);
    internal static void Save<T>(string path, T value)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }
}
