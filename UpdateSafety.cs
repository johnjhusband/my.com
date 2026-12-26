// Reads update and rollback records under data\updates, reports app health, and launches the external rollback script.
using System.Diagnostics;
using System.Text.Json;

namespace MyDot;

/// <summary>A saved known-good app copy: folder name, version, when it was saved and whether it was verified healthy.</summary>
internal sealed record KnownGoodVersion(string Name, string Version, DateTimeOffset SavedAt, bool Verified);

// App side of the rollback safety net. The restore/watchdog work itself is done by runtime\rollback-lib.ps1 outside the app,
// so it keeps working when a new build is broken. This class only reads update records, reports health and shows notices.
/// <summary>Application-side helpers for the update rollback safety net.</summary>
internal static class UpdateSafety
{
    private static string Updates(string root) => Path.Combine(root, "data", "updates");

    /// <summary>True when the version appears in data\updates\blocked-versions.json or the file cannot be read; false only if the file is missing.</summary>
    public static bool IsBlocked(string root, string version)
    {
        try
        {
            var path = Path.Combine(Updates(root), "blocked-versions.json");
            if (!File.Exists(path)) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return json.RootElement.TryGetProperty("versions", out var list) && list.ValueKind == JsonValueKind.Array &&
                list.EnumerateArray().Any(v => v.TryGetProperty("version", out var name) && name.GetString() == version);
        }
        // An unreadable blocklist fails closed: a version that may have been blocked is not auto-installed.
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Lists saved known-good copies (metadata file plus matching folder), newest first.</summary>
    public static IReadOnlyList<KnownGoodVersion> KnownGood(string root)
    {
        var directory = Path.Combine(Updates(root), "known-good");
        var found = new List<KnownGoodVersion>();
        if (!Directory.Exists(directory)) return found;
        foreach (var meta in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(meta);
                if (!Directory.Exists(Path.Combine(directory, name))) continue;
                using var json = JsonDocument.Parse(File.ReadAllText(meta));
                var e = json.RootElement;
                found.Add(new(name, e.GetProperty("version").GetString()!, e.GetProperty("savedAt").GetDateTimeOffset(),
                    e.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True));
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { }
        }
        return found.OrderByDescending(k => k.SavedAt).ToList();
    }

    // The version "Roll back" would restore: newest verified copy that is not the running version.
    public static KnownGoodVersion? Previous(string root, string currentVersion)
    {
        var others = KnownGood(root).Where(k => k.Version != currentVersion).ToList();
        return others.FirstOrDefault(k => k.Verified) ?? others.FirstOrDefault();
    }

    // Healthy = window shown (UI up), supervisor runtime ready, the listening controller has reconciled its state at least once
    // and the supervisor model has answered for this version (or its check was inconclusive for a reason other than the model itself).
    public static bool ShouldReportHealthy(bool uiShown, bool runtimeReady, bool listeningInitialised, bool modelGateOpen) =>
        uiShown && runtimeReady && listeningInitialised && modelGateOpen;

    /// <summary>True when data\updates\model-verified.json says this version's supervisor model has already answered.</summary>
    public static bool ModelVerified(string root, string version)
    {
        try
        {
            var path = Path.Combine(Updates(root), "model-verified.json");
            if (!File.Exists(path)) return false;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return json.RootElement.TryGetProperty("version", out var v) && v.GetString() == version;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Records that the supervisor model answered for this version and clears any earlier failure record.</summary>
    public static void WriteModelVerified(string root, string version)
    {
        try
        {
            Directory.CreateDirectory(Updates(root));
            var path = Path.Combine(Updates(root), "model-verified.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { version, at = DateTimeOffset.UtcNow }));
            File.Move(path + ".tmp", path, true);
            File.Delete(Path.Combine(Updates(root), "health-failure.json"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Records that the supervisor model is unavailable for this version; the watchdog rolls the update back when it sees it. Contains no secrets or conversation text.</summary>
    public static void WriteHealthFailure(string root, string version, string code, string message)
    {
        try
        {
            Directory.CreateDirectory(Updates(root));
            var path = Path.Combine(Updates(root), "health-failure.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { version, code, message, at = DateTimeOffset.UtcNow }));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Records the running version as healthy in data\updates\healthy.json (written atomically); IO errors are ignored.</summary>
    public static void WriteHealthy(string root, string version)
    {
        try
        {
            Directory.CreateDirectory(Updates(root));
            var path = Path.Combine(Updates(root), "healthy.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { version, pid = Environment.ProcessId, at = DateTimeOffset.UtcNow }));
            File.Move(path + ".tmp", path, true);
        }
        catch (IOException) { }
    }

    // One-line text from the watchdog explaining a rollback; consumed once so it is shown a single time.
    public static string? TakeNotice(string root)
    {
        var path = Path.Combine(Updates(root), "rollback-notice.json");
        try
        {
            if (!File.Exists(path)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var text = json.RootElement.GetProperty("text").GetString();
            File.Move(path, Path.Combine(Updates(root), "rollback-notice.shown.json"), true);
            return string.IsNullOrWhiteSpace(text) ? null : text.ReplaceLineEndings(" ");
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    // A re-staged blocked version is discarded (manifest and its staging folder) so it is never installed automatically.
    public static void DiscardStaged(string root, string manifest)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            var stage = Path.GetFullPath(json.RootElement.GetProperty("stage").GetString()!);
            if (string.Equals(Path.GetDirectoryName(stage), Updates(root), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(stage).StartsWith("stage-", StringComparison.Ordinal) && Directory.Exists(stage))
                Directory.Delete(stage, true);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        try { File.Delete(manifest); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Starts Rollback-MyDot.ps1 outside the app; it waits for this process to exit, restores, and relaunches.
    public static void LaunchRollback(string root, string version)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(root, "Rollback-MyDot.ps1"),
            "-Root", root, "-Version", version, "-TargetPid", Environment.ProcessId.ToString() }) info.ArgumentList.Add(argument);
        if (Process.Start(info) == null) throw new IOException("Unable to start the rollback script.");
    }
}
