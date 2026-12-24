using System.Text.Json;

namespace MyDot;

internal enum EnterAction { None, Send, Newline }

// Request-box key rules and the dictation auto-send preference (data/composer-settings.json).
internal static class ComposerSettings
{
    private static string PathFor(string root) => Path.Combine(root, "data", "composer-settings.json");

    public static bool AutoSendOnMicOff(string root)
    {
        try
        {
            if (!File.Exists(PathFor(root))) return true;
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            return !(json.RootElement.TryGetProperty("autoSendOnMicOff", out var value) && value.ValueKind == JsonValueKind.False);
        }
        catch { return true; }
    }

    public static void SetAutoSendOnMicOff(string root, bool enabled) =>
        ConversationStore.Save(PathFor(root), new Dictionary<string, object> { ["autoSendOnMicOff"] = enabled });

    // What stopping the microphone does decides the button wording: with auto-send off the text only lands in the request box.
    public static string StopLabel(bool autoSend) => autoSend ? "Stop and submit" : "Stop and add to message";
    public static string DictatingLabel(bool autoSend) => autoSend ? "DICTATING - stop to submit" : "DICTATING - stop to add text to the message";

    public static EnterAction ForEnter(bool alt, bool shift, bool ctrl) =>
        alt || shift ? EnterAction.Newline : EnterAction.Send;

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
