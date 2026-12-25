using System.Text.Json;

namespace MyDot;

/// <summary>What pressing Enter in the request box should do.</summary>
internal enum EnterAction { Send, Newline }

// Request-box key rules and the dictation auto-send preference (data/composer-settings.json).
/// <summary>Static helpers for request-box key handling, dictation button wording and the persisted auto-send setting.</summary>
internal static class ComposerSettings
{
    private static string PathFor(string root) => Path.Combine(root, "data", "composer-settings.json");

    /// <summary>Reads the dictation auto-send preference; defaults to true when the file is missing or unreadable.</summary>
    public static bool AutoSendOnMicOff(string root)
    {
        try
        {
            if (!File.Exists(PathFor(root))) return true;
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            return !(json.RootElement.TryGetProperty("autoSendOnMicOff", out var value) && value.ValueKind == JsonValueKind.False);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return true; }
    }

    /// <summary>Persists the dictation auto-send preference.</summary>
    public static void SetAutoSendOnMicOff(string root, bool enabled) =>
        ConversationStore.Save(PathFor(root), new Dictionary<string, object> { ["autoSendOnMicOff"] = enabled });

    // What stopping the microphone does decides the button wording: with auto-send off the text only lands in the request box.
    public static string StopLabel(bool autoSend) => autoSend ? "Stop and submit" : "Stop and add to message";
    public static string DictatingLabel(bool autoSend) => autoSend ? "DICTATING - stop to submit" : "DICTATING - stop to add text to the message";

    /// <summary>Alt or Shift with Enter inserts a newline; Enter otherwise sends     (Ctrl is not a modifier here).</summary>
        public static EnterAction ForEnter(bool alt, bool shift) =>
        alt || shift ? EnterAction.Newline : EnterAction.Send;

    /// <summary>True when there is non-blank text or at least one attachment to send.</summary>
    public static bool CanSubmit(string text, int attachments) => !string.IsNullOrWhiteSpace(text) || attachments > 0;

    // Dictated text is appended to whatever was already typed, separated by whitespace.
    public static string AppendDictation(string existing, string dictated)
    {
        dictated = dictated.Trim();
        if (string.IsNullOrWhiteSpace(existing)) return dictated;
        var head = existing.TrimEnd();
        var separator = existing.Length > head.Length ? existing[head.Length..] : " ";
        return head + separator + dictated;
    }
}
