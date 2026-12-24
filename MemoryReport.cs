using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MyDot;

internal sealed record MemorySample(DateTimeOffset At, double CopilotMb, int LiveWorkers, int WarmWorkers, int RuntimeCount, bool WhisperLoaded);
internal sealed record MemoryBucket(int LiveSessions, int Samples, double MeanMb, double MinMb, double MaxMb);
internal sealed record MemoryReportResult(int Samples, int Days, List<MemoryBucket> Buckets, double? SlopeMbPerSession, double? InterceptMb, double? Correlation, double? WhisperUnloadedMeanAppMb, int UnloadEvents, int LoadEvents);

// Reads data\telemetry\*.jsonl (numbers only) and estimates how much copilot-runtime memory each live worker session costs.
// A least-squares fit of copilotRuntimeMB against liveWorkers gives MB per additional session; buckets show the raw averages.
internal static class MemoryReport
{
    public static List<MemorySample> ReadSamples(string telemetryDirectory, int days, DateTime? now = null)
    {
        var samples = new List<MemorySample>();
        if (!Directory.Exists(telemetryDirectory)) return samples;
        var cutoff = (now ?? DateTime.Now).Date.AddDays(-Math.Max(1, days) + 1);
        foreach (var file in Directory.GetFiles(telemetryDirectory, "*.jsonl").OrderBy(f => f))
        {
            if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < cutoff) continue;
            foreach (var line in ReadLines(file))
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var e = doc.RootElement;
                    if (Str(e, "kind") != "sample" || !e.TryGetProperty("copilotRuntimeMB", out var mb) || mb.ValueKind != JsonValueKind.Number) continue;
                    if (!DateTimeOffset.TryParse(Str(e, "t"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
                    samples.Add(new MemorySample(at, mb.GetDouble(), Int(e, "liveWorkers"), Int(e, "warmWorkers"), Int(e, "copilotRuntimeCount"), e.TryGetProperty("whisperLoaded", out var w) && w.ValueKind == JsonValueKind.True));
                }
                catch (JsonException) { }
            }
        }
        return samples;
    }

    public static (int Unloads, int Loads) CountModelEvents(string telemetryDirectory)
    {
        int unloads = 0, loads = 0;
        if (!Directory.Exists(telemetryDirectory)) return (0, 0);
        foreach (var file in Directory.GetFiles(telemetryDirectory, "*.jsonl"))
            foreach (var line in ReadLines(file))
            {
                if (line.Contains("\"kind\":\"model-unload\"")) unloads++;
                else if (line.Contains("\"kind\":\"model-load\"")) loads++;
            }
        return (unloads, loads);
    }

    private static IEnumerable<string> ReadLines(string path)
    {
        try { return File.ReadAllLines(path); } catch (IOException) { return Array.Empty<string>(); }
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    public static MemoryReportResult Analyze(IReadOnlyList<MemorySample> samples, int days, int unloads = 0, int loads = 0)
    {
        var buckets = samples.GroupBy(s => s.LiveWorkers).OrderBy(g => g.Key)
            .Select(g => new MemoryBucket(g.Key, g.Count(), Math.Round(g.Average(s => s.CopilotMb), 1), Math.Round(g.Min(s => s.CopilotMb), 1), Math.Round(g.Max(s => s.CopilotMb), 1))).ToList();
        double? slope = null, intercept = null, correlation = null;
        if (samples.Count >= 3 && buckets.Count >= 2)
        {
            var n = samples.Count;
            var mx = samples.Average(s => (double)s.LiveWorkers); var my = samples.Average(s => s.CopilotMb);
            var sxx = samples.Sum(s => (s.LiveWorkers - mx) * (s.LiveWorkers - mx));
            var syy = samples.Sum(s => (s.CopilotMb - my) * (s.CopilotMb - my));
            var sxy = samples.Sum(s => (s.LiveWorkers - mx) * (s.CopilotMb - my));
            if (sxx > 0) { slope = Math.Round(sxy / sxx, 1); intercept = Math.Round(my - sxy / sxx * mx, 1); if (syy > 0) correlation = Math.Round(sxy / Math.Sqrt(sxx * syy), 2); }
        }
        return new MemoryReportResult(samples.Count, days, buckets, slope, intercept, correlation, null, unloads, loads);
    }

    public static string ToMarkdown(MemoryReportResult r)
    {
        var text = new StringBuilder();
        text.AppendLine("# myDot per-session memory report").AppendLine();
        text.AppendLine($"Samples with copilot-runtime memory: {r.Samples} (last {r.Days} day(s)). Numbers only; no conversation content.").AppendLine();
        if (r.Samples == 0) { text.AppendLine("No samples yet. Run myDot for a while (telemetry samples every 5 s) and try again."); return text.ToString(); }
        text.AppendLine("| Live worker sessions | Samples | Mean copilot-runtime MB | Min | Max |").AppendLine("|---:|---:|---:|---:|---:|");
        foreach (var b in r.Buckets) text.AppendLine($"| {b.LiveSessions} | {b.Samples} | {b.MeanMb:0.0} | {b.MinMb:0.0} | {b.MaxMb:0.0} |");
        text.AppendLine();
        if (r.SlopeMbPerSession is { } slope)
            text.AppendLine($"Estimated cost per additional live session: **{slope:0.0} MB** (baseline {r.InterceptMb:0.0} MB at zero live sessions; correlation {r.Correlation:0.00}).");
        else text.AppendLine("Not enough variation in live session count to estimate a per-session cost (need at least two different counts).");
        text.AppendLine().AppendLine($"Whisper model events recorded: {r.UnloadEvents} unload, {r.LoadEvents} load.");
        text.AppendLine().AppendLine("Method: ordinary least squares of copilotRuntimeMB (working set of copilot-runtime processes under the Node host) against liveWorkers (idle-warm + starting + running + awaiting-approval). Correlation near 1 means memory tracks session count.");
        return text.ToString();
    }

    // myDot.exe --memory-report [--days N] [--out FOLDER]; reads data\telemetry only.
    public static int RunCommand(string root, string[] args)
    {
        string? Option(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var days = int.TryParse(Option("--days"), out var d) ? Math.Clamp(d, 1, 30) : 7;
        var telemetry = Path.Combine(root, "data", "telemetry");
        var (unloads, loads) = CountModelEvents(telemetry);
        var report = Analyze(ReadSamples(telemetry, days), days, unloads, loads);
        var markdown = ToMarkdown(report);
        var output = Option("--out") ?? Path.Combine(root, "data");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "memory-report.md"), markdown);
        Console.WriteLine(markdown);
        Console.WriteLine("Written: " + Path.Combine(output, "memory-report.md"));
        return 0;
    }
}
