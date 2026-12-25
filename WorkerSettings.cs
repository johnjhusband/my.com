using System.Text.Json;

namespace MyDot;

// Shared with runtime/files.mjs: data/worker-settings.json, allowAll defaults to true.
/// <summary>Reads and writes data\worker-settings.json: auto-approve and warm-session limits.</summary>
internal static class WorkerSettings
{
    private static string PathFor(string root) => Path.Combine(root, "data", "worker-settings.json");
    /// <summary>Whether workers auto-approve actions; true unless the file explicitly sets allowAll to false.</summary>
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
    /// <summary>Saves allowAll, preserving other settings in the file.</summary>
    public static void SetAllowAll(string root, bool enabled) => Write(root, new Dictionary<string, object> { ["allowAll"] = enabled });

    // Warm-session limits; same defaults and ranges as runtime/lifecycle.mjs (lifecycleSettings), which re-reads the file per use.
    /// <summary>Idle minutes before a warm session is released, maximum warm sessions, and maximum live sessions.</summary>
    public sealed record Limits(int IdleMinutes, int MaxWarm, int MaxLive)
    {
        /// <summary>Defaults: 20 idle minutes, 3 warm, 6 live.</summary>
        public static readonly Limits Defaults = new(20, 3, 6);
        /// <summary>Clamps to idle 1-240 minutes, warm 0-6, and live between max(1, warm) and 12.</summary>
        public static Limits Clamp(int idleMinutes, int maxWarm, int maxLive)
        {
            var warm = Math.Clamp(maxWarm, 0, 6);
            return new(Math.Clamp(idleMinutes, 1, 240), warm, Math.Clamp(maxLive, Math.Max(1, warm), 12));
        }
    }

    /// <summary>Loads the clamped limits (keys warmIdleMinutes, maxWarm, maxLive); defaults when the file is missing or unreadable.</summary>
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

    /// <summary>Clamps and saves the limits, preserving other settings; returns the values actually stored.</summary>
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
    /// <summary>Status text describing the current approval mode.</summary>
    public static string Label(bool allowAll) => allowAll
        ? "Supervisor + workers: ALLOW ALL (auto-approve ON)"
        : "Supervisor + workers: ask before each action";
}
