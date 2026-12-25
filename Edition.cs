// Edition selection: names, wake words and single-instance identity for this process.

using System.Text.Json;

namespace MyDot;

// Which edition this process is (Cortana on the Copilot engine, or Claude on the Claude engine). Each edition runs from its own
// folder with its own data, so the edition decides names, wake words, single-instance identity and the startup registry value.
// The values below are the legacy 0.15.7 literals; the default edition is exactly the 0.15.7 app and is used whenever nothing
// else is selected. Selection order: --edition, MYDOT_EDITION, <root>\data\edition.txt, then "cortana".
/// <summary>Identity and settings of one edition: assistant and spoken names, wake names, single-instance mutex and pipe prefix, and the startup registry value.</summary>
/// <param name="StartListeningPrivate">Whether listening starts in private mode.</param>
internal sealed record EditionInfo(
    string Id, string Engine, string AssistantName, string SpokenName, string[] WakeNames, string VocabularyPrompt,
    string Mutex, string PipePrefix, string StartupRegistryValue,
    bool StartListeningPrivate)
{
    /// <summary>True for the default (Cortana) edition.</summary>
    public bool IsDefault => Id == Edition.DefaultId;
    /// <summary>Display name of the engine ("Copilot", "Claude", or the raw engine id).</summary>
    public string EngineLabel => Engine switch { "copilot" => "Copilot", "claude" => "Claude", _ => Engine };
    /// <summary>The default edition's built-in values, also used for any field an edition file omits.</summary>
    public static readonly EditionInfo Legacy = new(
        "cortana", "copilot", "Cortana", "Court Anna", ["Cortana", "Court Anna", "myDot"],
        "Court Anna, what time is it? Hey Cortana. myDot.", @"Local\myDot.Resident", "myDot.Show", "myDot", false);
}

/// <summary>Holds the process-wide <see cref="EditionInfo"/> and resolves which edition to use.</summary>
internal static class Edition
{
    /// <summary>Id of the default edition.</summary>
    public const string DefaultId = "cortana";
    private static EditionInfo? current;

    /// <summary>The selected edition; falls back to <see cref="EditionInfo.Legacy"/> until <see cref="Init"/> runs.</summary>
    public static EditionInfo Current => current ??= EditionInfo.Legacy;

    /// <summary>Resolves the edition id from <c>--edition</c>, the MYDOT_EDITION variable, then data\edition.txt; an empty or invalid id gives the default.</summary>
    public static string SelectedId(string root, string[] args, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var index = Array.IndexOf(args, "--edition");
        var id = index >= 0 && index + 1 < args.Length ? args[index + 1] : env("MYDOT_EDITION");
        if (string.IsNullOrWhiteSpace(id))
        {
            try { id = File.ReadAllText(Path.Combine(root, "data", "edition.txt")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { id = null; }
        }
        id = id?.Trim().ToLowerInvariant();
        return !string.IsNullOrEmpty(id) && System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z][a-z0-9-]{0,30}$") ? id : DefaultId;
    }

    // Throws for an edition that is selected but not declared, so a broken Claude folder never silently runs as Cortana.
    public static EditionInfo Init(string root, string[] args, Func<string, string?>? env = null)
    {
        current = Load(root, SelectedId(root, args, env));
        return current;
    }

    /// <summary>Reads the edition declared by an engine\...\edition.json under <paramref name="root"/>; the default id needs no file, any other unknown id throws.</summary>
    public static EditionInfo Load(string root, string id)
    {
        var folder = Path.Combine(root, "engine");
        if (Directory.Exists(folder))
            foreach (var file in Directory.GetDirectories(folder).Select(d => Path.Combine(d, "edition.json")).Where(File.Exists))
            {
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(file));
                    var e = json.RootElement;
                    if (Str(e, "edition") != id) continue;
                    var wake = e.TryGetProperty("wake", out var w) ? w : default;
                    var names = wake.ValueKind == JsonValueKind.Object && wake.TryGetProperty("names", out var n) && n.ValueKind == JsonValueKind.Array
                        ? n.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "").Where(x => x.Length > 0).ToArray() : EditionInfo.Legacy.WakeNames;
                    var single = e.TryGetProperty("singleInstance", out var s) ? s : default;
                    var legacy = EditionInfo.Legacy;
                    var assistant = Str(e, "assistantName") ?? legacy.AssistantName;
                    var mutex = (single.ValueKind == JsonValueKind.Object ? Str(single, "mutex") : null) ?? legacy.Mutex;
                    var pipe = (single.ValueKind == JsonValueKind.Object ? Str(single, "pipePrefix") : null) ?? legacy.PipePrefix;
                    var registry = Str(e, "startupRegistryValue") ?? legacy.StartupRegistryValue;
                    // These values become a kernel object name, a pipe name and a registry value name: refuse anything else.
                    if (!System.Text.RegularExpressions.Regex.IsMatch(mutex, @"^Local\\[A-Za-z0-9._-]{1,60}$") ||
                        !System.Text.RegularExpressions.Regex.IsMatch(pipe, "^[A-Za-z0-9._-]{1,60}$") ||
                        !System.Text.RegularExpressions.Regex.IsMatch(registry, "^[A-Za-z0-9._ -]{1,60}$")) continue;
                    return new EditionInfo(
                        id, Str(e, "engine") ?? legacy.Engine, assistant, Str(e, "spokenName") ?? assistant, names,
                        (wake.ValueKind == JsonValueKind.Object ? Str(wake, "vocabularyPrompt") : null) ?? legacy.VocabularyPrompt,
                        mutex, pipe, registry,
                        e.TryGetProperty("startListeningPrivate", out var p) && p.ValueKind == JsonValueKind.True);
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { /* unreadable edition file: skipped */ }
            }
        if (id == DefaultId) return EditionInfo.Legacy;
        throw new InvalidOperationException($"Unknown edition \"{id}\": no engine\\<engine>\\edition.json declares it.");
    }

    // The listening consent notice, worded for the edition. The default edition's text is returned unchanged.
    public static string ConsentWording(string text)
    {
        if (Current.IsDefault) return text;
        var names = string.Join(" or ", Current.WakeNames.Select(n => $"\"{n}\""));
        return text.Replace("Listening is ON by default; privacy is the hotkey.", "This edition starts PRIVATE; resume listening with the hotkey.")
            .Replace("\"Cortana\" (spoken \"Court Anna\") or \"myDot\"", names);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
