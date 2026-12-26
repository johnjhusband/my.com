// Self-tests for the private-information filter: placeholders, failure and timeout fallback, switch, idle unload, screenshot mapping and the real model when installed.

using System.Drawing;

namespace MyDot;

// Backlog B3 self-tests. All text is made up; a fake model stands in except in the one real-model test, which is skipped when the model files are not installed. No audio, no network.
/// <summary>Self-tests for <see cref="PrivacyFilter"/>, <see cref="PrivacyRegionDetector"/> and <see cref="PrivacyResidency"/>.</summary>
internal static class PrivacySelfTests
{
    private static void Expect(bool ok, string what) { if (!ok) throw new Exception("Privacy filter: " + what); }

    // Finds the literal words in the list and reports each as the given label; can be slowed down or made to throw.
    private sealed class FakeFinder(Dictionary<string, string> words, int delayMs = 0, bool fail = false) : ISpanFinder
    {
        public bool Cancelled, Disposed;
        public IReadOnlyList<PrivateSpan> Find(string text)
        {
            if (fail) throw new InvalidOperationException("model crashed");
            if (delayMs > 0) Thread.Sleep(delayMs);
            var found = new List<PrivateSpan>();
            foreach (var (word, label) in words)
                for (var at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + word.Length, StringComparison.Ordinal))
                    found.Add(new PrivateSpan(at, word.Length, label, 0.9f));
            return found.OrderBy(s => s.Start).ToList();
        }
        public void Cancel() => Cancelled = true;
        public void Dispose() => Disposed = true;
    }

    private static readonly Dictionary<string, string> Fake = new() { ["Ada Lovelace"] = "person", ["ada@example.test"] = "email" };

    public static void Run(string testRoot, string realRoot, List<string> tests)
    {
        CheckReplacement(testRoot, tests);
        CheckFailureAndTimeouts(testRoot, tests);
        CheckSwitchAndSettings(testRoot, tests);
        CheckIdleUnload(testRoot, tests);
        CheckFiles(testRoot, tests);
        CheckDetector(testRoot, tests);
        CheckHelperProcess(testRoot, tests);
        CheckRealModel(realRoot, tests);
    }

    private static PrivacyFilter Filter(string root, Func<ISpanFinder> loader, int loadMs = 2000, int checkMs = 2000) =>
        new(root, TimeSpan.FromMilliseconds(loadMs), TimeSpan.FromMilliseconds(checkMs), loader);

    private static void CheckReplacement(string root, List<string> tests)
    {
        using var filter = Filter(root, () => new FakeFinder(Fake));
        var result = filter.CleanAsync("Mail Ada Lovelace at ada@example.test today; nothing else.").GetAwaiter().GetResult();
        Expect(result.Failure == null && result.Replaced == 2 && result.Text == "Mail [PERSON] at [EMAIL] today; nothing else.", "Private items were not replaced by placeholders: " + result.Text);
        var plain = filter.CleanAsync("A plain sentence.").GetAwaiter().GetResult();
        Expect(plain.Replaced == 0 && plain.Text == "A plain sentence." && plain.Failure == null, "Text without private items must stay unchanged.");
        Expect(filter.Status == PrivacyStatus.Active, "A loaded model must show as active.");
        var seen = new List<PrivacyCheck>();
        filter.CheckCompleted += seen.Add;
        filter.CleanAsync("Mail Ada Lovelace today", "dictation").GetAwaiter().GetResult();
        Expect(seen.Count == 1 && seen[0].Source == "dictation" && seen[0].Replaced == 1 && !seen[0].Failed && !filter.Busy, "A check must report its source and span count, without text.");
        Expect(typeof(PrivacyCheck).GetProperties().All(p => p.PropertyType != typeof(string) || p.Name == "Source"), "A check record must hold no text.");
        Expect(PrivacyFilter.Replace("x ada@example.test y", [new PrivateSpan(2, 16, "email", 1f)]) == "x [EMAIL] y", "Replace must use the placeholder of the label.");
        tests.Add("Privacy filter (B3): private items are replaced by placeholders such as [PERSON] and [EMAIL], text without any is unchanged, and a loaded model shows as active.");
    }

    private static void CheckFailureAndTimeouts(string root, List<string> tests)
    {
        var works = false;
        using var filter = Filter(root, () => works ? new FakeFinder(Fake) : throw new FileNotFoundException("model file missing"));
        var failed = filter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult();
        Expect(failed.Failure != null && failed.Text == "Ada Lovelace" && failed.Replaced == 0, "A load failure must return the original text and a reason.");
        Expect(filter.Status == PrivacyStatus.Failed && filter.LastFailure != null, "A failed load must show as failed.");
        works = true;
        Expect(filter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult() is { Failure: null, Text: "[PERSON]" }, "The next use must retry and recover.");
        Expect(filter.Status == PrivacyStatus.Active && filter.LastFailure == null, "A successful use must clear the failure.");

        var crash = new FakeFinder(Fake, fail: true);
        using var crashing = Filter(root, () => crash);
        Expect(crashing.CleanAsync("Ada Lovelace").GetAwaiter().GetResult() is { Failure: not null, Text: "Ada Lovelace" }, "A crash while checking must come back as a failure with the original text.");

        var slow = new FakeFinder(Fake, delayMs: 1500);
        using var slowFilter = Filter(root, () => slow, checkMs: 200);
        var timed = slowFilter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult();
        Expect(timed.Failure != null && timed.Failure.Contains("did not finish") && timed.Text == "Ada Lovelace" && slow.Cancelled, "A slow check must time out, ask the model to stop and return the original text.");

        using var slowLoad = Filter(root, () => { Thread.Sleep(1500); return new FakeFinder(Fake); }, loadMs: 200);
        Expect(slowLoad.CleanAsync("Ada Lovelace").GetAwaiter().GetResult() is { Failure: not null } t && t.Failure.Contains("did not load"), "A slow load must time out with a clear reason.");
        tests.Add("Privacy filter (B3): a failed load, a crash and a timeout (check and load) return the original text with a reason instead of throwing, the status shows failed, and the next use retries and recovers.");
    }

    private static void CheckSwitchAndSettings(string root, List<string> tests)
    {
        var dir = Path.Combine(root, "privacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        try
        {
            Expect(PrivacySettings.Enabled(dir), "The filter must be on by default.");
            var loads = 0;
            var finder = new FakeFinder(Fake);
            using var filter = Filter(dir, () => { loads++; return finder; });
            filter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult();
            filter.SetEnabled(false);
            Expect(!filter.Enabled && !PrivacySettings.Enabled(dir) && filter.Status == PrivacyStatus.Off, "Turning it off must persist and show OFF.");
            Expect(finder.Disposed, "Turning it off must unload the model.");
            var off = filter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult();
            Expect(off is { Text: "Ada Lovelace", Failure: null, Replaced: 0 } && loads == 1, "With the switch off, text passes unchanged and the model is not loaded.");
            Expect(!new PrivacyFilter(dir).Enabled, "A new filter must read the saved off switch.");
            filter.SetEnabled(true);
            Expect(filter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult().Text == "[PERSON]" && loads == 2, "Turning it on again must load and filter.");
        }
        finally { Directory.Delete(dir, true); }
        tests.Add("Privacy filter (B3): the Settings switch defaults to on, persists, unloads the model when turned off, lets text through unchanged without loading anything, and works again when turned on.");
    }

    private static void CheckIdleUnload(string root, List<string> tests)
    {
        var now = DateTimeOffset.UtcNow;
        var idle = TimeSpan.FromMinutes(PrivacyResidency.IdleMinutes);
        Expect(PrivacyResidency.ShouldUnload(true, false, now - idle, now) && !PrivacyResidency.ShouldUnload(true, false, now - idle + TimeSpan.FromSeconds(1), now), "Unload must happen exactly after the idle period.");
        Expect(!PrivacyResidency.ShouldUnload(true, true, now - idle * 2, now) && !PrivacyResidency.ShouldUnload(false, false, now - idle * 2, now), "A busy or unloaded model must not be unloaded.");
        var finder = new FakeFinder(Fake);
        using var filter = Filter(root, () => finder);
        filter.CleanAsync("Ada Lovelace").GetAwaiter().GetResult();
        filter.UnloadIfIdle(DateTimeOffset.UtcNow);
        Expect(!finder.Disposed && filter.Status == PrivacyStatus.Active, "A recently used model must stay loaded.");
        filter.UnloadIfIdle(DateTimeOffset.UtcNow + idle + TimeSpan.FromSeconds(5));
        Expect(finder.Disposed && filter.Status == PrivacyStatus.Ready, "An idle model must be unloaded and show as ready to reload.");
        tests.Add("Privacy filter (B3): the idle policy unloads a loaded, idle model after 10 minutes (not before, not while busy) and the next use reloads it.");
    }

    private static void CheckFiles(string root, List<string> tests)
    {
        var dir = Path.Combine(root, "privacy-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var note = Path.Combine(dir, "note.txt"); File.WriteAllText(note, "Call Ada Lovelace.");
            var binary = Path.Combine(dir, "photo.png"); File.WriteAllText(binary, "Ada Lovelace");
            using var filter = Filter(root, () => new FakeFinder(Fake));
            Expect(filter.CleanFileAsync(note).GetAwaiter().GetResult() is { Failure: null, Replaced: 1 } && File.ReadAllText(note) == "Call [PERSON].", "A text attachment must be cleaned in place.");
            Expect(filter.CleanFileAsync(binary).GetAwaiter().GetResult().Failure == null && File.ReadAllText(binary) == "Ada Lovelace", "Non-text attachments are left alone.");
            using var broken = Filter(root, () => throw new IOException("no model"));
            File.WriteAllText(note, "Call Ada Lovelace.");
            Expect(broken.CleanFileAsync(note).GetAwaiter().GetResult().Failure != null && File.ReadAllText(note) == "Call Ada Lovelace.", "A failed check must leave the file unchanged and report the failure.");
        }
        finally { Directory.Delete(dir, true); }
        tests.Add("Privacy filter (B3): plain-text attachments are cleaned in place, other file types are not touched, and a failed check leaves the file as it was and reports it.");
    }

    private static void CheckDetector(string root, List<string> tests)
    {
        using var bmp = new Bitmap(300, 100);
        var line1 = new OcrLine("Contact Ada Lovelace now", [new OcrWord("Contact", new Rectangle(10, 10, 60, 14)), new OcrWord("Ada", new Rectangle(80, 10, 30, 14)), new OcrWord("Lovelace", new Rectangle(115, 10, 70, 14)), new OcrWord("now", new Rectangle(190, 10, 30, 14))]);
        var line2 = new OcrLine("ada@example.test", [new OcrWord("ada@example.test", new Rectangle(10, 40, 120, 14))]);
        using var filter = Filter(root, () => new FakeFinder(Fake));
        var detector = new PrivacyRegionDetector(filter);
        var regions = detector.Detect(bmp, [line1, line2]);
        Expect(regions.Count == 3 && regions.Count(r => r.Category == "person") == 2 && regions.Count(r => r.Category == "email") == 1, "The person's two words and the email word must be selected, nothing else.");
        Expect(!regions.Any(r => r.Box.Contains(new Point(20, 17)) || r.Box.Contains(new Point(200, 17))), "Words that are not private must not be selected.");
        Expect(detector.LastFailure == null && detector.Name == "private-info-model", "A working check must report no failure.");
        using var broken = Filter(root, () => throw new IOException("no model"));
        var failing = new PrivacyRegionDetector(broken);
        Expect(failing.Detect(bmp, [line1]).Count == 0 && failing.LastFailure != null, "A failed check must return no regions and record the failure.");
        var offDir = Path.Combine(root, "privacy-det-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(offDir, "data"));
        try
        {
            using var switched = new PrivacyFilter(offDir, null, null, () => new FakeFinder(Fake));
            switched.SetEnabled(false);
            var offDetector = new PrivacyRegionDetector(switched);
            Expect(offDetector.Detect(bmp, [line1]).Count == 0 && offDetector.LastFailure == null, "A switched-off filter must select nothing and report no failure.");
        }
        finally { Directory.Delete(offDir, true); }
        tests.Add("Privacy filter (B3): the screenshot detector (IRegionDetector on the OCR text) selects only the word boxes of private items, records a failed check instead of throwing, and does nothing when the switch is off.");
    }

    // A stand-in for the helper process: PowerShell speaking the same line protocol, so a crash, a hang and a kill can be tested without the model.
    private static System.Diagnostics.ProcessStartInfo StandIn(string script)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add(script);
        return start;
    }

    private const string Ready = "'{\"ready\":true}'; ";
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static void CheckHelperProcess(string root, List<string> tests)
    {
        using (var good = new GlinerProcess(StandIn(Ready + "[Console]::In.ReadLine() | Out-Null; '{\"spans\":[{\"start\":2,\"length\":3,\"label\":\"email\",\"score\":0.9}]}'"), Wait))
        {
            var spans = good.Find("x abc y");
            Expect(good.IsAlive && spans.Count == 1 && spans[0].Start == 2 && spans[0].Length == 3 && spans[0].Label == "email", "The helper protocol answer was not read correctly.");
        }
        var failedToLoad = false;
        try { using var bad = new GlinerProcess(StandIn("'{\"error\":\"no model\"}'; exit 2"), Wait); }
        catch (IOException) { failedToLoad = true; }
        Expect(failedToLoad, "A helper that cannot load the model must make loading fail, not hang.");
        failedToLoad = false;
        try { using var gone = new GlinerProcess(StandIn("exit 3"), Wait); }
        catch (IOException) { failedToLoad = true; }
        Expect(failedToLoad, "A helper that exits before it is ready must make loading fail.");

        // A crash in the middle of a check: the app gets a failure, keeps running, and the next check starts a fresh helper.
        var loads = 0;
        using var filter = Filter(root, () => ++loads == 1
            ? new GlinerProcess(StandIn(Ready + "[Console]::In.ReadLine() | Out-Null; exit 7"), Wait)
            : new GlinerProcess(StandIn(Ready + "[Console]::In.ReadLine() | Out-Null; '{\"spans\":[{\"start\":0,\"length\":3,\"label\":\"email\",\"score\":0.9}]}'"), Wait), 30000, 30000);
        var crashed = filter.CleanAsync("abc one").GetAwaiter().GetResult();
        Expect(crashed.Failure != null && crashed.Text == "abc one" && crashed.Replaced == 0, "A helper crash must come back as a failure with the text unchanged.");
        Expect(filter.Status == PrivacyStatus.Failed, "After a helper crash the status must show failed.");
        var recovered = filter.CleanAsync("abc two").GetAwaiter().GetResult();
        Expect(recovered.Failure == null && recovered.Text == "[EMAIL] two" && loads == 2, "After a crash the next check must start a fresh helper and work.");

        // A hung helper is ended by Cancel (what the timeout does); the caller gets an exception, not a hang.
        using var hung = new GlinerProcess(StandIn(Ready + "[Console]::In.ReadLine() | Out-Null; Start-Sleep 120"), Wait);
        var pending = Task.Run(() => { try { hung.Find("abc"); return false; } catch (IOException) { return true; } });
        Thread.Sleep(500);
        hung.Cancel();
        Expect(pending.Wait(Wait) && pending.Result && !hung.IsAlive, "Cancelling a hung check must end the helper and make the check fail.");
        tests.Add("Privacy filter (B3, out of process): the model runs in a separate helper process; a helper that cannot load, exits early, crashes mid-check or hangs (killed by Cancel) gives a failure the app handles, and the next check starts a fresh helper.");
    }
    private static void CheckRealModel(string realRoot, List<string> tests)
    {
        var filter = new PrivacyFilter(realRoot);
        if (!File.Exists(Path.Combine(filter.ModelDirectory, "model_quint8.onnx")) || !File.Exists(Path.Combine(filter.ModelDirectory, "tokenizer.json")))
        {
            tests.Add("Privacy filter (B3) real model: SKIPPED, the GLiNER files are not installed under data\\models\\gliner (the installer downloads them).");
            return;
        }
        using (filter)
        {
            var tokenizer = GlinerTokenizer.Load(Path.Combine(filter.ModelDirectory, "tokenizer.json"));
            Expect(tokenizer.EncodeWord("Hi").SequenceEqual([2684]), "Tokenizer ids differ from the reference.");
            const string text = "Hi, this is Marcus Delgado. Call +1 415 555 0173 or write to ada.byron@example.test.";
            var result = filter.CleanAsync(text).GetAwaiter().GetResult();
            Expect(result.Failure == null, "The real model failed: " + result.Failure);
            Expect(!result.Text.Contains("Marcus") && !result.Text.Contains("415") && !result.Text.Contains("ada.byron"), "The real model left private items in: " + result.Text);
            Expect(result.Replaced >= 3 && result.Text.Contains("[PHONE]") && result.Text.StartsWith("Hi, this is ["), "The real model output is wrong: " + result.Text);
            var clean = filter.CleanAsync("The quarterly report is due on Friday.").GetAwaiter().GetResult();
            Expect(clean.Replaced == 0, "The real model flagged a sentence without private content: " + clean.Text);
            foreach (var plain in new[] { "I can't read the install status", "I can't read the install status.", "I am checking it. We can't read it. You said he can't.", "Please check that I can see the status, then tell me what it says.", "Yes, I will fix it.", "Call me, I think you know." })
            {
                var r = filter.CleanAsync(plain).GetAwaiter().GetResult();
                Expect(r.Failure == null && r.Text == plain, "The real model replaced ordinary words: " + r.Text);
            }
            Expect(filter.CleanAsync("John can't read it").GetAwaiter().GetResult().Text.StartsWith("[PERSON]"), "A real first name must still be replaced.");
        }
        Expect(!GlinerModel.Plausible(["I"], "person", 0.9f) && !GlinerModel.Plausible(["he"], "person", 0.49f) && !GlinerModel.Plausible(["status"], "medical condition", 0.31f)
            && !GlinerModel.Plausible(["Marcus"], "person", 0.3f) && GlinerModel.Plausible(["Marcus"], "person", 0.6f) && GlinerModel.Plausible(["ada.byron@example.test"], "email", 0.31f),
            "The span plausibility rules are wrong.");
        tests.Add("Privacy filter (B3) real model (GLiNER UINT8 on the CPU, made-up text): a name, a phone number and an email address are removed from the text, a plain sentence is untouched, the real reported sentences with I/we/you/he/status are left alone while a first name is still replaced, and the tokenizer matches the reference ids.");
    }
}
