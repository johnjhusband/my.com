using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyDot;

// Word error rate (substitutions + deletions + insertions over reference words) after normalising case and punctuation.
internal static class WordErrorRate
{
    public sealed record Score(int Errors, int ReferenceWords, int Substitutions, int Deletions, int Insertions)
    {
        public double Rate => ReferenceWords == 0 ? (Insertions == 0 ? 0 : 1) : (double)Errors / ReferenceWords;
    }

    public static string[] Tokens(string? text)
    {
        var clean = (text ?? "").ToLowerInvariant().Replace('\u2019', '\'');
        clean = Regex.Replace(clean, @"[^\p{L}\p{N}']+", " ").Trim(' ', '\'');
        clean = Regex.Replace(clean, @"(?<![\p{L}\p{N}])'|'(?![\p{L}\p{N}])", " ");
        return clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    public static Score Compute(string? reference, string? hypothesis)
    {
        var r = Tokens(reference);
        var h = Tokens(hypothesis);
        var cost = new int[r.Length + 1, h.Length + 1];
        for (var i = 0; i <= r.Length; i++) cost[i, 0] = i;
        for (var j = 0; j <= h.Length; j++) cost[0, j] = j;
        for (var i = 1; i <= r.Length; i++)
            for (var j = 1; j <= h.Length; j++)
                cost[i, j] = Math.Min(Math.Min(cost[i - 1, j] + 1, cost[i, j - 1] + 1), cost[i - 1, j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
        int sub = 0, del = 0, ins = 0, a = r.Length, b = h.Length;
        while (a > 0 || b > 0)
        {
            if (a > 0 && b > 0 && cost[a, b] == cost[a - 1, b - 1] + (r[a - 1] == h[b - 1] ? 0 : 1)) { if (r[a - 1] != h[b - 1]) sub++; a--; b--; }
            else if (a > 0 && cost[a, b] == cost[a - 1, b] + 1) { del++; a--; }
            else { ins++; b--; }
        }
        return new Score(sub + del + ins, r.Length, sub, del, ins);
    }
}

internal sealed record ComparisonEngine(string Name, Func<string, CancellationToken, Task<string>> Transcribe);

internal sealed record ClipResult(string File, string Reference, string Hypothesis, int Errors, int Words, double Wer, double Seconds, string? Error);
internal sealed record EngineReport(string Engine, int Clips, int Failed, int Errors, int Words, double Wer, int Substitutions, int Deletions, int Insertions, double DecodeSeconds, double AudioSeconds, List<ClipResult> Results);
internal sealed record ComparisonReport(DateTime CreatedUtc, string Folder, int Clips, List<EngineReport> Engines, List<string> Skipped);

// Offline comparison of speech engines on a folder of recordings: every NAME.wav needs a NAME.txt holding the words actually
// spoken. No microphone is opened. Run with: myDot.exe --speech-compare <folder> (see README, "Comparing Whisper and Parakeet").
internal static class SpeechCompare
{
    public static List<(string Wav, string Reference)> Discover(string folder, List<string>? skipped = null)
    {
        var found = new List<(string, string)>();
        foreach (var wav in Directory.EnumerateFiles(folder, "*.wav").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var reference = Path.ChangeExtension(wav, ".txt");
            if (!File.Exists(reference)) { skipped?.Add($"{Path.GetFileName(wav)}: no {Path.GetFileName(reference)} reference text"); continue; }
            var text = File.ReadAllText(reference).Trim();
            if (text.Length == 0) { skipped?.Add($"{Path.GetFileName(wav)}: reference text is empty"); continue; }
            found.Add((wav, text));
        }
        return found;
    }

    public static async Task<ComparisonReport> RunAsync(string folder, IReadOnlyList<ComparisonEngine> engines, CancellationToken token, Func<string, double>? audioSeconds = null)
    {
        var skipped = new List<string>();
        var clips = Discover(folder, skipped);
        var reports = new List<EngineReport>();
        foreach (var engine in engines)
        {
            var results = new List<ClipResult>();
            double decode = 0, audio = 0;
            foreach (var (wav, reference) in clips)
            {
                token.ThrowIfCancellationRequested();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var text = ""; string? error = null;
                try { text = await engine.Transcribe(wav, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { error = e.Message; }
                var seconds = clock.Elapsed.TotalSeconds;
                var score = WordErrorRate.Compute(reference, error == null ? text : "");
                decode += seconds;
                audio += audioSeconds?.Invoke(wav) ?? 0;
                results.Add(new ClipResult(Path.GetFileName(wav), reference, text, score.Errors, score.ReferenceWords, Math.Round(score.Rate, 4), Math.Round(seconds, 2), error));
            }
            int errors = results.Sum(r => r.Errors), words = results.Sum(r => r.Words);
            int sub = 0, del = 0, ins = 0;
            foreach (var r in results) { var s = WordErrorRate.Compute(r.Reference, r.Error == null ? r.Hypothesis : ""); sub += s.Substitutions; del += s.Deletions; ins += s.Insertions; }
            reports.Add(new EngineReport(engine.Name, results.Count, results.Count(r => r.Error != null), errors, words,
                words == 0 ? 0 : Math.Round((double)errors / words, 4), sub, del, ins, Math.Round(decode, 2), Math.Round(audio, 2), results));
        }
        return new ComparisonReport(DateTime.UtcNow, Path.GetFileName(folder), clips.Count, reports, skipped);
    }

    public static string ToMarkdown(ComparisonReport report)
    {
        var text = new StringBuilder();
        text.AppendLine($"# Speech engine comparison ({report.CreatedUtc:yyyy-MM-dd HH:mm} UTC)").AppendLine();
        text.AppendLine($"Folder: {report.Folder}. Clips with reference text: {report.Clips}.").AppendLine();
        text.AppendLine("| Engine | Clips | Failed | Words | Errors | WER | Sub | Del | Ins | Decode s | Audio s |").AppendLine("|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var e in report.Engines)
            text.AppendLine($"| {e.Engine} | {e.Clips} | {e.Failed} | {e.Words} | {e.Errors} | {e.Wer:P1} | {e.Substitutions} | {e.Deletions} | {e.Insertions} | {e.DecodeSeconds:0.0} | {e.AudioSeconds:0.0} |");
        text.AppendLine();
        if (report.Engines.Count > 1 && report.Clips > 0)
        {
            text.AppendLine("## Per clip WER").AppendLine().Append("| Clip |");
            foreach (var e in report.Engines) text.Append($" {e.Engine} |");
            text.AppendLine().Append("|---|");
            foreach (var _ in report.Engines) text.Append("---|");
            text.AppendLine();
            for (var i = 0; i < report.Clips; i++)
            {
                text.Append($"| {report.Engines[0].Results[i].File} |");
                foreach (var e in report.Engines) text.Append($" {(e.Results[i].Error != null ? "failed" : e.Results[i].Wer.ToString("P0"))} |");
                text.AppendLine();
            }
            text.AppendLine();
        }
        text.AppendLine("## Recommendation").AppendLine().AppendLine(Recommend(report)).AppendLine();
        foreach (var skip in report.Skipped) text.AppendLine($"- Skipped {skip}");
        return text.ToString();
    }

    private static bool IsWake(ClipResult clip) => clip.Reference.Contains("cortana", StringComparison.OrdinalIgnoreCase);

    private static (double Wer, int Words) Subset(EngineReport engine, Func<ClipResult, bool> pick)
    {
        var rows = engine.Results.Where(pick).ToList();
        var words = rows.Sum(r => r.Words);
        return (words == 0 ? 0 : (double)rows.Sum(r => r.Errors) / words, words);
    }

    // Plain-language verdict on whether Parakeet alone can replace Whisper. Wake phrases are judged separately because a missed wake word is the worst failure.
    public static string Recommend(ComparisonReport report)
    {
        var whisper = report.Engines.FirstOrDefault(e => e.Engine.StartsWith("Whisper", StringComparison.OrdinalIgnoreCase));
        var parakeet = report.Engines.FirstOrDefault(e => e.Engine.StartsWith("Parakeet", StringComparison.OrdinalIgnoreCase));
        if (whisper == null || parakeet == null) return "Cannot recommend: both engines must run on the same clips (see the skipped notes).";
        if (report.Clips < 20) return $"Not enough data: only {report.Clips} clips. Record at least 20 before choosing an engine.";
        var all = parakeet.Wer - whisper.Wer;
        var wakeP = Subset(parakeet, IsWake); var wakeW = Subset(whisper, IsWake);
        var speedP = parakeet.AudioSeconds > 0 ? parakeet.DecodeSeconds / parakeet.AudioSeconds : 0;
        var speedW = whisper.AudioSeconds > 0 ? whisper.DecodeSeconds / whisper.AudioSeconds : 0;
        var facts = $"Overall WER: Parakeet {parakeet.Wer:P1}, Whisper {whisper.Wer:P1}. Wake phrases: Parakeet {wakeP.Wer:P1}, Whisper {wakeW.Wer:P1}. Decode time per audio second: Parakeet {speedP:0.00}, Whisper {speedW:0.00}.";
        string verdict;
        if (all <= 0.01 && wakeP.Wer <= wakeW.Wer + 0.05) verdict = "RECOMMENDATION: Parakeet is as accurate as Whisper. Make Parakeet the single engine and remove Whisper.";
        else if (all >= 0.02 || wakeP.Wer > wakeW.Wer + 0.10) verdict = "RECOMMENDATION: Whisper is clearly more accurate. Keep Whisper and do not drop it.";
        else verdict = "RECOMMENDATION: Too close to call. Keep both engines for now, or record more sentences.";
        return verdict + " " + facts;
    }

    public static string ToJson(ComparisonReport report) => JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });

    // Command line entry: --speech-compare <folder> [--engines whisper,parakeet] [--out <folder>] [--download-parakeet]
    public static int RunCommand(string root, string[] args)
    {
        var at = Array.IndexOf(args, "--speech-compare");
        var explicitFolder = at >= 0 && at + 1 < args.Length && !args[at + 1].StartsWith("--");
        if (at < 0) { Console.Error.WriteLine("Usage: myDot.exe --speech-compare [folder with NAME.wav + NAME.txt] [--engines whisper,parakeet] [--out <folder>] [--download-parakeet]"); return 2; }
        var folder = Path.GetFullPath(explicitFolder ? args[at + 1] : SpeechRecord.DefaultFolder(root));
        if (!Directory.Exists(folder)) { Console.Error.WriteLine("Folder not found: " + folder); return 2; }
        string Option(string name, string fallback) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
        var wanted = Option("--engines", "whisper,parakeet").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s.ToLowerInvariant()).ToHashSet();
        var output = Path.GetFullPath(Option("--out", folder));
        Directory.CreateDirectory(output);
        using var cancel = new CancellationTokenSource(TimeSpan.FromHours(2));
        var engines = new List<ComparisonEngine>();
        var notes = new List<string>();
        LocalSpeech? whisper = null;
        SherpaTranscriber? parakeet = null;
        try
        {
            if (wanted.Contains("whisper"))
            {
                whisper = new LocalSpeech(root);
                whisper.InitializeAsync(Console.WriteLine, cancel.Token).GetAwaiter().GetResult();
                engines.Add(new ComparisonEngine($"Whisper ({whisper.ActiveProfile?.Label})", (path, token) => whisper.TranscribeAsync(path, token, WakeWord.VocabularyPrompt)));
            }
            if (wanted.Contains("parakeet"))
            {
                if (!SherpaModel.IsInstalled(root) && !args.Contains("--download-parakeet")) notes.Add("Parakeet skipped: model not downloaded (add --download-parakeet to fetch the 482 MB CC-BY-4.0 model).");
                else
                {
                    parakeet = new SherpaTranscriber(root);
                    parakeet.EnsureLoadedAsync(Console.WriteLine).GetAwaiter().GetResult();
                    if (!parakeet.Ready) notes.Add("Parakeet skipped: " + parakeet.Detail);
                    else engines.Add(new ComparisonEngine("Parakeet-TDT 0.6B v2 int8", (path, token) => DictationChunker.TranscribeAsync(path, part => Task.Run(() => parakeet.Transcribe(part, token), token), token)));
                }
            }
            if (engines.Count == 0) { foreach (var note in notes) Console.Error.WriteLine(note); Console.Error.WriteLine("No engine available."); return 1; }
            var report = RunAsync(folder, engines, cancel.Token, path => { using var r = new NAudio.Wave.AudioFileReader(path); return r.TotalTime.TotalSeconds; }).GetAwaiter().GetResult();
            report.Skipped.AddRange(notes);
            File.WriteAllText(Path.Combine(output, "speech-compare.json"), ToJson(report));
            File.WriteAllText(Path.Combine(output, "speech-compare.md"), ToMarkdown(report));
            Console.WriteLine(ToMarkdown(report));
            Console.WriteLine("Written: " + Path.Combine(output, "speech-compare.md"));
            return report.Clips == 0 ? 1 : 0;
        }
        finally { whisper?.DisposeAsync().AsTask().GetAwaiter().GetResult(); parakeet?.Dispose(); }
    }
}
