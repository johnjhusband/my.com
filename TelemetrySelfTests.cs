// Self-tests for telemetry hang detection and Copilot login pinning.

using System.Collections.Concurrent;

namespace MyDot;

// Synthetic hang and settings checks: no audio, no microphone, no real tokens.
/// <summary>Self-tests for telemetry (synthetic UI hang detection, record retention) and Copilot login pinning, with synthetic data only.</summary>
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
            // Reads share the file with the writer (a plain ReadAllText blocked appends and lost records, the cause of the one-off failure).
            string ReadLog()
            {
                try
                {
                    using var stream = new FileStream(Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    return reader.ReadToEnd();
                }
                catch (IOException) { return ""; }
            }
            var wait = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < wait && !ReadLog().Contains("\"kind\":\"hang\"")) { tel.Flush(); Thread.Sleep(50); }
            tel.SampleNow(); tel.Flush();
            if (tel.HangCount != 1) throw new Exception($"Expected one hang, got {tel.HangCount}.");
            if (tel.LongestHangMs < 300 || !tel.LastHangCause.Contains("synthetic-render > synthetic-file-io")) throw new Exception("Hang cause or duration missing: " + tel.LastHangCause);
            var log = ReadLog();
            foreach (var kind in new[] { "\"kind\":\"hang-start\"", "\"kind\":\"hang\"", "\"kind\":\"slow-op\"", "\"kind\":\"sample\"", "workingSetMB", "managedHeapMB", "gc2", "systemAvailableMB", "conversationChars" })
                if (!log.Contains(kind)) throw new Exception("Telemetry log lacks " + kind);
            queue.CompleteAdding();

            // Retention: 7 days and a size cap, oldest first.
            var today = DateTime.Now.Date;
            string Day(int back) => today.AddDays(-back).ToString("yyyy-MM-dd");
            foreach (var name in new[] { Day(22), Day(8), Day(3), Day(1), Day(0) })
                File.WriteAllBytes(Path.Combine(dir, name + ".jsonl"), new byte[1000]);
            tel.Flush();
            tel.Prune(capBytes: 2500, now: today);
            var left = new DirectoryInfo(dir).GetFiles("20*.jsonl").Select(f => f.Name).OrderBy(n => n).ToList();
            if (left.Contains(Day(22) + ".jsonl") || left.Contains(Day(8) + ".jsonl") || left.Count != 2 || left[^1] != Day(0) + ".jsonl")
                throw new Exception("Retention left: " + string.Join(",", left));
            tests.Add("Telemetry: synthetic UI hang is detected with duration and breadcrumb cause, slow-op and sample records are written (counts and sizes only), retention prunes by age and size.");

            if (CopilotAuthSettings.Load(testRoot) != CopilotAuthSettings.DefaultLogin || CopilotAuthSettings.DefaultLogin.Length != 0) throw new Exception("Pinned login must default to not pinned (empty).");
            CopilotAuthSettings.Save(testRoot, "example-user_1");
            if (CopilotAuthSettings.Load(testRoot) != "example-user_1") throw new Exception("Pinned login did not persist.");
            CopilotAuthSettings.Save(testRoot, " \u200Bexample_work \r\n");
            if (CopilotAuthSettings.Load(testRoot) != "example_work" || !CopilotAuthSettings.ValidLogin("example_work")) throw new Exception("Underscore login or pasted whitespace was rejected.");
            if (CopilotAuthSettings.ValidLogin("bad name") || CopilotAuthSettings.ValidLogin("-x") || CopilotAuthSettings.ValidLogin("")) throw new Exception("Invalid login accepted.");
            File.Delete(Path.Combine(testRoot, "data", "copilot-auth.json"));
            tests.Add("Copilot auth pinning: pinned login defaults to empty (not pinned), persists, rejects invalid names (synthetic accounts only).");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
