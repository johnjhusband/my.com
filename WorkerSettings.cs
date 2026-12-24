using System.Text.Json;

namespace MyDot;

// Shared with runtime/files.mjs: data/worker-settings.json, allowAll defaults to true.
internal static class WorkerSettings
{
    private static string PathFor(string root) => Path.Combine(root, "data", "worker-settings.json");
    public static bool AllowAll(string root)
    {
        try
        {
            if (!File.Exists(PathFor(root))) return true;
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            return !(json.RootElement.TryGetProperty("allowAll", out var value) && value.ValueKind == JsonValueKind.False);
        }
        catch { return true; }
    }
    public static void SetAllowAll(string root, bool enabled)
    {
        var settings = new Dictionary<string, object> { ["allowAll"] = enabled };
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            foreach (var key in new[] { "stallSeconds", "warmIdleMinutes", "maxWarm", "maxLive" })
                if (json.RootElement.TryGetProperty(key, out var number) && number.TryGetInt32(out var value))
                    settings[key] = value;
        }
        catch { /* no existing settings to preserve */ }
        ConversationStore.Save(PathFor(root), settings);
    }
    public static string Label(bool allowAll) => allowAll
        ? "Supervisor + workers: ALLOW ALL (auto-approve ON)"
        : "Supervisor + workers: ask before each action";
}
