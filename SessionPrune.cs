using System.Text;
using System.Text.RegularExpressions;

namespace MyDot;

// Maintenance for the Copilot CLI session store (~\.copilot\session-state). Dry run by default; nothing is ever deleted unless
// --apply is passed explicitly, and the app never runs this on its own. A session folder is protected (kept) when:
//   - its name is referenced anywhere in myDot's task ledger or continuity state (workers and supervisor),
//   - it has a live inuse.<pid>.lock (any running Copilot process, including active workers),
//   - anything inside its top level or the folder itself changed within the age limit,
//   - its name is not a GUID (not a session folder).
/// <summary>One log entry per session folder: name, path, newest activity (UTC), size in bytes (only counted for removal candidates), decision ("remove", "removed", "keep", "gone") and the reason.</summary>
internal sealed record PruneEntry(string Name, string Path, DateTime LastWriteUtc, long Bytes, string Decision, string Reason);

/// <summary>Result of planning or applying a prune: the folder, the age limit in days, whether deletion was applied, and the entries.</summary>
internal sealed record PruneReport(string StateDirectory, int Days, bool Applied, List<PruneEntry> Entries)
{
    /// <summary>Number of sessions marked for removal.</summary>
    public int Candidates => Entries.Count(e => e.Decision == "remove");
    /// <summary>Number of sessions actually deleted.</summary>
    public int Removed => Entries.Count(e => e.Decision == "removed");
    /// <summary>Total bytes of sessions marked for removal or removed.</summary>
    public long CandidateBytes => Entries.Where(e => e.Decision is "remove" or "removed").Sum(e => e.Bytes);
}

/// <summary>Plans and applies removal of stale Copilot CLI session folders.</summary>
internal static class SessionPrune
{
    /// <summary>Minimum allowed age limit in days, and the default used by the command.</summary>
    public const int MinDays = 7, DefaultDays = 30;
    private static readonly Regex Guid = new(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);
    private static readonly Regex GuidAnywhere = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    /// <summary>The per-user Copilot CLI session-state folder.</summary>
    public static string DefaultStateDirectory() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "session-state");

    // Every GUID mentioned in myDot's ledger/continuity files is treated as referenced (conservative).
    public static HashSet<string> ReferencedSessions(string root)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "tasks.json", "continuity.json", "runtime-status.json", "app-status.json" })
        {
            var path = Path.Combine(root, "data", name);
            if (!File.Exists(path)) continue;
            try { foreach (Match m in GuidAnywhere.Matches(File.ReadAllText(path))) ids.Add(m.Value); } catch (IOException) { }
        }
        return ids;
    }

    /// <summary>Builds a dry-run plan; the age limit is raised to at least <see cref="MinDays"/>. <paramref name="processAlive"/> overrides the process-liveness check (for tests).</summary>
    public static PruneReport Plan(string stateDirectory, HashSet<string> referenced, int days, DateTime nowUtc, Func<int, bool>? processAlive = null)
    {
        days = Math.Max(MinDays, days);
        processAlive ??= IsProcessAlive;
        var entries = new List<PruneEntry>();
        if (!Directory.Exists(stateDirectory)) return new PruneReport(stateDirectory, days, false, entries);
        var cutoff = nowUtc.AddDays(-days);
        foreach (var directory in new DirectoryInfo(stateDirectory).GetDirectories().OrderBy(d => d.LastWriteTimeUtc))
        {
            var newest = Newest(directory);
            string decision = "remove", reason = $"no activity for {Math.Floor((nowUtc - newest).TotalDays)} days";
            if (!Guid.IsMatch(directory.Name)) { decision = "keep"; reason = "not a session folder"; }
            else if (referenced.Contains(directory.Name)) { decision = "keep"; reason = "referenced by the myDot ledger"; }
            else if (HasLiveLock(directory, processAlive)) { decision = "keep"; reason = "in use by a running process"; }
            else if (newest > cutoff) { decision = "keep"; reason = "recent activity"; }
            entries.Add(new PruneEntry(directory.Name, directory.FullName, newest, decision == "remove" ? SizeOf(directory) : 0, decision, reason));
        }
        return new PruneReport(stateDirectory, days, false, entries);
    }

    // Deletes only entries the plan marked "remove", re-checking each one right before removal.
    public static PruneReport Apply(PruneReport plan, HashSet<string> referenced, DateTime nowUtc, Func<int, bool>? processAlive = null)
    {
        processAlive ??= IsProcessAlive;
        var cutoff = nowUtc.AddDays(-plan.Days);
        var result = new List<PruneEntry>();
        foreach (var entry in plan.Entries)
        {
            if (entry.Decision != "remove") { result.Add(entry); continue; }
            var directory = new DirectoryInfo(entry.Path);
            try
            {
                if (!directory.Exists) { result.Add(entry with { Decision = "gone", Reason = "already removed" }); continue; }
                if (referenced.Contains(entry.Name) || HasLiveLock(directory, processAlive) || Newest(directory) > cutoff)
                { result.Add(entry with { Decision = "keep", Reason = "became active; skipped" }); continue; }
                directory.Delete(true);
                var siblingLock = Path.Combine(plan.StateDirectory, entry.Name + ".lock");
                if (File.Exists(siblingLock) && new FileInfo(siblingLock).LastWriteTimeUtc <= cutoff) File.Delete(siblingLock);
                result.Add(entry with { Decision = "removed", Reason = "deleted" });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                result.Add(entry with { Decision = "keep", Reason = "could not delete: " + error.Message });
            }
        }
        return plan with { Applied = true, Entries = result };
    }

    private static DateTime Newest(DirectoryInfo directory)
    {
        var newest = directory.LastWriteTimeUtc;
        try
        {
            foreach (var file in directory.EnumerateFileSystemInfos())
                if (file.LastWriteTimeUtc > newest) newest = file.LastWriteTimeUtc;
        }
        catch (IOException) { newest = DateTime.UtcNow; }
        catch (UnauthorizedAccessException) { newest = DateTime.UtcNow; }
        return newest;
    }

    private static bool HasLiveLock(DirectoryInfo directory, Func<int, bool> alive)
    {
        try
        {
            foreach (var file in directory.EnumerateFiles("inuse.*.lock"))
            {
                var parts = file.Name.Split('.');
                if (parts.Length >= 3 && int.TryParse(parts[1], out var pid) && alive(pid)) return true;
                if (parts.Length < 3) return true;
            }
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
        return false;
    }

    private static bool IsProcessAlive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }

    private static long SizeOf(DirectoryInfo directory)
    {
        try { return directory.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
        catch { return 0; }
    }

    /// <summary>Formats the report as plain text for the console and the last-run file.</summary>
    public static string ToText(PruneReport report)
    {
        var text = new StringBuilder();
        text.AppendLine(report.Applied ? "Copilot session prune: APPLIED" : "Copilot session prune: DRY RUN (nothing was deleted; add --apply to delete)");
        text.AppendLine($"Folder: {report.StateDirectory}");
        text.AppendLine($"Older than {report.Days} days, not referenced by myDot, not in use. Sessions seen: {report.Entries.Count}.");
        foreach (var e in report.Entries.Where(e => e.Decision is "remove" or "removed"))
            text.AppendLine($"  {(e.Decision == "removed" ? "REMOVED" : "would remove")} {e.Name}  {e.Bytes / 1048576.0:0.0} MB  last activity {e.LastWriteUtc:yyyy-MM-dd}");
        foreach (var group in report.Entries.Where(e => e.Decision == "keep").GroupBy(e => e.Reason).OrderByDescending(g => g.Count()))
            text.AppendLine($"  kept {group.Count()}: {group.Key}");
        text.AppendLine(report.Applied
            ? $"Removed {report.Removed} session(s), {report.CandidateBytes / 1048576.0:0.0} MB."
            : $"{report.Candidates} session(s) would be removed, {report.CandidateBytes / 1048576.0:0.0} MB.");
        return text.ToString();
    }

    // myDot.exe --prune-sessions [--days N] [--apply] [--state-dir PATH]. Never part of normal startup.
    /// <summary>Command-line entry: plans, deletes only when --apply is given, prints the report and saves it to data\prune-sessions-last.txt. Always returns 0.</summary>
    public static int RunCommand(string root, string[] args)
    {
        string? Option(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var days = int.TryParse(Option("--days"), out var d) ? d : DefaultDays;
        var directory = Option("--state-dir") ?? DefaultStateDirectory();
        var apply = args.Contains("--apply");
        var referenced = ReferencedSessions(root);
        var plan = Plan(directory, referenced, days, DateTime.UtcNow);
        if (apply) plan = Apply(plan, referenced, DateTime.UtcNow);
        Console.Write(ToText(plan));
        try { File.WriteAllText(Path.Combine(root, "data", "prune-sessions-last.txt"), ToText(plan)); } catch (IOException) { }
        return 0;
    }
}
