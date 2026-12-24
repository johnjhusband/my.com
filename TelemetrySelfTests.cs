using System.Collections.Concurrent;

namespace MyDot;

// Synthetic hang and settings checks: no audio, no microphone, no real tokens.
internal static class TelemetrySelfTests
{
    public static void Run(string testRoot, List<string> tests)
    {
        var dir = Path.Combine(testRoot, "telemetry-test");
        Directory.CreateDirectory(dir);
        try
        {
            // A fake UI thread that pumps queued actions; the watchdog pings it exactly like the real form.
            var queue = new BlockingCollection<Action>();
            using var tel = new Telemetry(dir, a => { queue.Add(a); return true; }, pingMs: 40, hangMs: 300, slowMs: 250, sampleMs: 100000);
            tel.Gauges = () => new Dictionary<string, object?> { ["conversationEntries"] = 3, ["conversationChars"] = 42L };
            var ui = new Thread(() =>
            {
                tel.AttachUiThread();
                foreach (var action in queue.GetConsumingEnumerable()) action();
            }) { IsBackground = true };
            ui.Start();
            Thread.Sleep(100);
            tel.Start();
            Thread.Sleep(200);
            if (tel.HangCount != 0) throw new Exception("An idle UI thread was reported as hung.");
            var done = new ManualResetEventSlim();
            queue.Add(() =>
            {
                using (tel.Begin("synthetic-render")) { using (tel.Begin("synthetic-file-io")) Thread.Sleep(1000); }
                done.Set();
            });
            done.Wait(5000);
            var wait = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < wait && !File.ReadAllText(Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl")).Contains("\"kind\":\"hang\"")) { tel.Flush(); Thread.Sleep(50); }
            tel.SampleNow(); tel.Flush();
            if (tel.HangCount != 1) throw new Exception($"Expected one hang, got {tel.HangCount}.");
            if (tel.LongestHangMs < 300 || !tel.LastHangCause.Contains("synthetic-render > synthetic-file-io")) throw new Exception("Hang cause or duration missing: " + tel.LastHangCause);
            var log = File.ReadAllText(Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl"));
            foreach (var kind in new[] { "\"kind\":\"hang-start\"", "\"kind\":\"hang\"", "\"kind\":\"slow-op\"", "\"kind\":\"sample\"", "workingSetMB", "managedHeapMB", "gc2", "systemAvailableMB", "conversationChars" })
                if (!log.Contains(kind)) throw new Exception("Telemetry log lacks " + kind);
            queue.CompleteAdding();

            // Retention: 7 days and a size cap, oldest first.
            var today = new DateTime(2026, 12, 23);
            // The live log above is named after the real date; remove it so only the synthetic fixture dates are measured.
            File.Delete(Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl"));
            foreach (var name in new[] { "2026-12-01", "2026-12-15", "2026-12-20", "2026-12-22", "2026-12-23" })
                File.WriteAllBytes(Path.Combine(dir, name + ".jsonl"), new byte[1000]);
            tel.Flush();
            tel.Prune(capBytes: 2500, now: today);
            var left = new DirectoryInfo(dir).GetFiles("2026-*.jsonl").Select(f => f.Name).OrderBy(n => n).ToList();
            if (left.Contains("2026-12-01.jsonl") || left.Contains("2026-12-15.jsonl") || left.Count != 2 || left[^1] != "2026-12-23.jsonl")
                throw new Exception("Retention left: " + string.Join(",", left));
            tests.Add("Telemetry: synthetic UI hang is detected with duration and breadcrumb cause, slow-op and sample records are written (counts and sizes only), retention prunes by age and size.");

            if (CopilotAuthSettings.Load(testRoot) != "jhusband_microsoft") throw new Exception("Pinned login default changed.");
            CopilotAuthSettings.Save(testRoot, "example-user_1");
            if (CopilotAuthSettings.Load(testRoot) != "example-user_1") throw new Exception("Pinned login did not persist.");
            if (CopilotAuthSettings.ValidLogin("bad name") || CopilotAuthSettings.ValidLogin("-x") || CopilotAuthSettings.ValidLogin("")) throw new Exception("Invalid login accepted.");
            File.Delete(Path.Combine(testRoot, "data", "copilot-auth.json"));
            tests.Add("Copilot auth pinning: pinned login defaults to jhusband_microsoft, persists, rejects invalid names (synthetic accounts only).");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
