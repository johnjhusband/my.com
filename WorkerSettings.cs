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
    public static void SetAllowAll(string root, bool enabled) => Write(root, new Dictionary<string, object> { ["allowAll"] = enabled });

    // Warm-session limits; same defaults and ranges as runtime/lifecycle.mjs (lifecycleSettings), which re-reads the file per use.
    public sealed record Limits(int IdleMinutes, int MaxWarm, int MaxLive)
    {
        public static readonly Limits Defaults = new(20, 3, 6);
        public static Limits Clamp(int idleMinutes, int maxWarm, int maxLive)
        {
            var warm = Math.Clamp(maxWarm, 0, 6);
            return new(Math.Clamp(idleMinutes, 1, 240), warm, Math.Clamp(maxLive, Math.Max(1, warm), 12));
        }
    }

    public static Limits LoadLimits(string root)
    {
        try
        {
            if (!File.Exists(PathFor(root))) return Limits.Defaults;
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            int Read(string key, int fallback) => json.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;
            return Limits.Clamp(Read("warmIdleMinutes", Limits.Defaults.IdleMinutes), Read("maxWarm", Limits.Defaults.MaxWarm), Read("maxLive", Limits.Defaults.MaxLive));
        }
        catch { return Limits.Defaults; }
    }

    public static Limits SaveLimits(string root, int idleMinutes, int maxWarm, int maxLive)
    {
        var limits = Limits.Clamp(idleMinutes, maxWarm, maxLive);
        Write(root, new Dictionary<string, object> { ["warmIdleMinutes"] = limits.IdleMinutes, ["maxWarm"] = limits.MaxWarm, ["maxLive"] = limits.MaxLive });
        return limits;
    }

    // Applies the changes on top of the existing file so allowAll, stallSeconds and the other limits are preserved.
    private static void Write(string root, Dictionary<string, object> changes)
    {
        var settings = new Dictionary<string, object>();
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.True) settings[property.Name] = true;
                else if (property.Value.ValueKind == JsonValueKind.False) settings[property.Name] = false;
                else if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var value)) settings[property.Name] = value;
            }
        }
        catch { /* no existing settings to preserve */ }
        foreach (var change in changes) settings[change.Key] = change.Value;
        Directory.CreateDirectory(Path.GetDirectoryName(PathFor(root))!);
        ConversationStore.Save(PathFor(root), settings);
    }
    public static string Label(bool allowAll) => allowAll
        ? "Supervisor + workers: ALLOW ALL (auto-approve ON)"
        : "Supervisor + workers: ask before each action";
}
