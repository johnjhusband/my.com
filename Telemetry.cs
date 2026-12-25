using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MyDot;

// Always-on, local-only diagnostics for UI hangs. Records numbers and operation tags only: never conversation text or transcripts.
// .NET cannot safely read another thread's stack, so the UI thread leaves "breadcrumbs" (a current-operation tag) that the
// watchdog thread reads when the UI thread stops answering its heartbeat.
/// <summary>A node in the UI thread's stack of in-flight operation tags (a linked list toward the outermost operation).</summary>
internal sealed class Crumb
{
    public readonly string Tag; public readonly long Start; public readonly Crumb? Parent;
    public Crumb(string tag, long start, Crumb? parent) { Tag = tag; Start = start; Parent = parent; }
}

/// <summary>Disposable scope returned by <see cref="Telemetry.Begin"/>; disposing it ends the operation. A default value does nothing.</summary>
internal readonly struct OpScope : IDisposable
{
    private readonly Telemetry? owner; private readonly Crumb? crumb;
    internal OpScope(Telemetry owner, Crumb crumb) { this.owner = owner; this.crumb = crumb; }
    public void Dispose() { if (owner != null && crumb != null) owner.End(crumb); }
}

/// <summary>UI-hang watchdog and process sampler. Writes numbers and operation tags to daily jsonl files, retaining 7 days and 100 MB.</summary>
internal sealed class Telemetry : IDisposable
{
    /// <summary>The active instance, if any.</summary>
    internal static Telemetry? Current;
    /// <summary>Begins a tagged operation on the current instrumentation instance; does nothing when none exists or when called off the UI thread.</summary>
    public static OpScope Op(string tag) => Current?.Begin(tag) ?? default;

    /// <summary>Days of daily files kept.</summary>
    public const int RetentionDays = 7;
    /// <summary>Total size cap, in bytes, for all telemetry files.</summary>
    public const long SizeCapBytes = 100L * 1024 * 1024;
    private const long DayFileCapBytes = 40L * 1024 * 1024;

    private readonly string dir;
    private readonly Func<Action, bool> post;
    private readonly int pingMs, hangMs, slowMs, sampleMs;
    private readonly ConcurrentQueue<Dictionary<string, object?>> pending = new();
    private readonly object fileLock = new();
    private readonly Thread thread;
    private readonly CancellationTokenSource stop = new();
    private volatile Crumb? current;
    private int uiThreadId = -1;
    private (string Tag, double Ms, DateTimeOffset At)? lastDone;

    // Heartbeat state: touched by the watchdog thread and by the UI-thread callback.
    private long sentAt, ackedAt, maxLatencyTicks;
    private int outstanding;
    private bool inHang;
    private string hangChain = "";
    private double hangChainAgeMs;
    private long hangGcPauseStart; private int hangGen2Start;

    private int gen0, gen1, gen2; private long lastPauseTicks;
    private TimeSpan lastCpu; private long lastCpuAt; private ulong lastRead, lastWrite; private long lastIoAt;
    private DateTime lastPrune = DateTime.MinValue;
    private int sampleCounter;
    private double foundryMb;

    /// <summary>Optional callback adding extra named values to each sample.</summary>
    public Func<Dictionary<string, object?>>? Gauges { get; set; }
    /// <summary>Number of UI hangs detected so far.</summary>
    public int HangCount { get; private set; }
    /// <summary>Longest UI hang seen, in milliseconds.</summary>
    public double LongestHangMs { get; private set; }
    /// <summary>Operation chain or cause of the most recent hang.</summary>
    public string LastHangCause { get; private set; } = "";
    /// <summary>Latest sampled working set, in MB.</summary>
    public double WorkingSetMb { get; private set; }
    /// <summary>Latest sampled private memory, in MB.</summary>
    public double PrivateMb { get; private set; }
    /// <summary>Latest managed heap size, in MB.</summary>
    public double ManagedMb { get; private set; }

    /// <param name="dir">Folder for the daily jsonl files (created if missing).</param>
    /// <param name="post">Posts a callback to the UI thread; returns false if it could not be queued.</param>
    /// <param name="pingMs">Heartbeat interval in milliseconds.</param>
    /// <param name="hangMs">Unanswered-heartbeat time, in milliseconds, after which a hang is declared.</param>
    /// <param name="slowMs">Operations at least this long, in milliseconds, are logged as slow.</param>
    /// <param name="sampleMs">Interval in milliseconds between process samples.</param>
    public Telemetry(string dir, Func<Action, bool> post, int pingMs = 500, int hangMs = 2000, int slowMs = 250, int sampleMs = 5000)
    {
        this.dir = dir; this.post = post; this.pingMs = pingMs; this.hangMs = hangMs; this.slowMs = slowMs; this.sampleMs = sampleMs;
        Directory.CreateDirectory(dir);
        thread = new Thread(Loop) { IsBackground = true, Name = "myDot telemetry", Priority = ThreadPriority.BelowNormal };
    }

    /// <summary>Prunes old files and starts the watchdog thread.</summary>
    public void Start() { Prune(); thread.Start(); }
    /// <summary>Marks the calling thread as the UI thread; only that thread's operations are recorded.</summary>
    public void AttachUiThread() => uiThreadId = Environment.CurrentManagedThreadId;
    /// <summary>Stops the watchdog thread (waits up to 2 seconds) and flushes pending records.</summary>
    public void Dispose() { stop.Cancel(); if (thread.IsAlive) thread.Join(2000); Flush(); }

    /// <summary>Starts a tagged operation; a slow one is logged when the scope is disposed. Returns an inert scope when called off the UI thread.</summary>
    public OpScope Begin(string tag)
    {
        if (Environment.CurrentManagedThreadId != uiThreadId) return default;
        var crumb = new Crumb(tag, Stopwatch.GetTimestamp(), current);
        current = crumb;
        return new OpScope(this, crumb);
    }

    internal void End(Crumb crumb)
    {
        current = crumb.Parent;
        var ms = Stopwatch.GetElapsedTime(crumb.Start).TotalMilliseconds;
        lastDone = (crumb.Tag, ms, DateTimeOffset.Now);
        if (ms >= slowMs) Enqueue("slow-op", ("tag", crumb.Tag), ("ms", Math.Round(ms)), ("depth", Depth(crumb)));
    }

    private static int Depth(Crumb c) { var n = 0; for (var p = c.Parent; p != null; p = p.Parent) n++; return n; }

    // Slow calls measured elsewhere (bridge writes, host/app round trips).
    /// <summary>Logs a "slow-call" record when <paramref name="ms"/> (milliseconds) reaches the slow threshold.</summary>
    public void SlowCall(string tag, double ms) { if (ms >= slowMs) Enqueue("slow-call", ("tag", tag), ("ms", Math.Round(ms))); }

    // Model load/unload and similar lifecycle events: numbers and names only.
    /// <summary>Queues a lifecycle record of the given kind with named fields.</summary>
    public void Event(string kind, params (string Key, object? Value)[] fields) => Enqueue(kind, fields);

    private void Enqueue(string kind, params (string Key, object? Value)[] fields)
    {
        var e = new Dictionary<string, object?> { ["t"] = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture), ["kind"] = kind };
        foreach (var (key, value) in fields) e[key] = value;
        if (pending.Count < 5000) pending.Enqueue(e);
    }

    private void Loop()
    {
        var nextSample = Environment.TickCount64;
        while (!stop.IsCancellationRequested)
        {
            try { Heartbeat(); if (Environment.TickCount64 >= nextSample) { SampleNow(); nextSample = Environment.TickCount64 + sampleMs; } Flush(); }
            catch { }
            stop.Token.WaitHandle.WaitOne(pingMs);
        }
    }

    // Called on the watchdog thread every ping interval.
    internal void Heartbeat()
    {
        var now = Stopwatch.GetTimestamp();
        if (Interlocked.CompareExchange(ref outstanding, 1, 0) == 0)
        {
            Volatile.Write(ref sentAt, now);
            var sent = now;
            var posted = post(() =>
            {
                var done = Stopwatch.GetTimestamp();
                var latency = done - sent;
                if (latency > Interlocked.Read(ref maxLatencyTicks)) Interlocked.Exchange(ref maxLatencyTicks, latency);
                Volatile.Write(ref ackedAt, done);
                Volatile.Write(ref outstanding, 0);
            });
            if (!posted) Volatile.Write(ref outstanding, 0);
            return;
        }
        var waited = Stopwatch.GetElapsedTime(Volatile.Read(ref sentAt), now).TotalMilliseconds;
        if (!inHang && waited >= hangMs) BeginHang(waited);
        else if (inHang) LongestHangMs = Math.Max(LongestHangMs, waited);
    }

    private long hangSentAt;

    private void BeginHang(double waited)
    {
        inHang = true; HangCount++;
        hangSentAt = Volatile.Read(ref sentAt);
        var names = new List<string>();
        for (var c = current; c != null; c = c.Parent) names.Add(c.Tag);
        names.Reverse();
        hangChain = string.Join(" > ", names);
        var inner = current;
        hangChainAgeMs = inner == null ? 0 : Stopwatch.GetElapsedTime(inner.Start).TotalMilliseconds;
        hangGcPauseStart = GC.GetTotalPauseDuration().Ticks; hangGen2Start = GC.CollectionCount(2);
        LongestHangMs = Math.Max(LongestHangMs, waited);
        LastHangCause = hangChain.Length > 0 ? hangChain : "not in an instrumented operation";
        Enqueue("hang-start", ("waitedMs", Math.Round(waited)), ("operation", hangChain.Length > 0 ? hangChain : null), ("operationAgeMs", Math.Round(hangChainAgeMs)));
        // Watch for the end without waiting for the next ping to be sent.
        ThreadPool.QueueUserWorkItem(_ => WatchHangEnd());
    }

    private void WatchHangEnd()
    {
        while (!stop.IsCancellationRequested && Volatile.Read(ref outstanding) == 1) Thread.Sleep(25);
        if (!inHang) return;
        var duration = Stopwatch.GetElapsedTime(hangSentAt, Volatile.Read(ref ackedAt)).TotalMilliseconds;
        var gcPause = TimeSpan.FromTicks(GC.GetTotalPauseDuration().Ticks - hangGcPauseStart).TotalMilliseconds;
        var gen2 = GC.CollectionCount(2) - hangGen2Start;
        var cause = hangChain.Length > 0 ? hangChain
            : gcPause >= duration * 0.5 ? "garbage collection"
            : "not in an instrumented operation";
        LongestHangMs = Math.Max(LongestHangMs, duration);
        LastHangCause = cause;
        Enqueue("hang", ("durationMs", Math.Round(duration)), ("operation", hangChain.Length > 0 ? hangChain : null), ("operationAgeMsAtDetection", Math.Round(hangChainAgeMs)),
            ("cause", cause), ("gcPauseMsDuringHang", Math.Round(gcPause)), ("gen2DuringHang", gen2),
            ("lastCompletedOp", lastDone?.Tag), ("lastCompletedOpMs", lastDone == null ? null : Math.Round(lastDone.Value.Ms)));
        inHang = false;
        Flush();
    }

    internal void SampleNow()
    {
        var sample = new Dictionary<string, object?> { ["t"] = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture), ["kind"] = "sample" };
        using (var p = Process.GetCurrentProcess())
        {
            p.Refresh();
            WorkingSetMb = Mb(p.WorkingSet64); PrivateMb = Mb(p.PrivateMemorySize64);
            sample["workingSetMB"] = WorkingSetMb; sample["privateMB"] = PrivateMb;
            sample["threads"] = p.Threads.Count; sample["handles"] = p.HandleCount;
            var nowTicks = Stopwatch.GetTimestamp();
            if (lastCpuAt != 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(lastCpuAt, nowTicks).TotalSeconds;
                if (elapsed > 0) sample["cpuPercent"] = Math.Round((p.TotalProcessorTime - lastCpu).TotalSeconds / elapsed / Environment.ProcessorCount * 100, 1);
            }
            lastCpu = p.TotalProcessorTime; lastCpuAt = nowTicks;
            if (GetProcessIoCounters(p.Handle, out var io))
            {
                if (lastIoAt != 0)
                {
                    var elapsed = Stopwatch.GetElapsedTime(lastIoAt, nowTicks).TotalSeconds;
                    if (elapsed > 0) { sample["diskReadBytesPerSec"] = (long)((io.ReadTransferCount - lastRead) / elapsed); sample["diskWriteBytesPerSec"] = (long)((io.WriteTransferCount - lastWrite) / elapsed); }
                }
                lastRead = io.ReadTransferCount; lastWrite = io.WriteTransferCount; lastIoAt = nowTicks;
            }
        }
        ManagedMb = Mb(GC.GetTotalMemory(false));
        sample["managedHeapMB"] = ManagedMb;
        sample["nativeEstimateMB"] = Math.Round(PrivateMb - ManagedMb, 1);
        var g0 = GC.CollectionCount(0); var g1 = GC.CollectionCount(1); var g2 = GC.CollectionCount(2);
        var pause = GC.GetTotalPauseDuration();
        sample["gc0"] = g0; sample["gc1"] = g1; sample["gc2"] = g2; sample["gcPauseTotalMs"] = Math.Round(pause.TotalMilliseconds);
        var info = GC.GetGCMemoryInfo();
        sample["heapFragmentedMB"] = Mb(info.FragmentedBytes);
        var pauseDelta = TimeSpan.FromTicks(pause.Ticks - lastPauseTicks).TotalMilliseconds;
        if (lastPauseTicks != 0 && (g2 > gen2 || pauseDelta >= 100))
            Enqueue("gc", ("gen2Delta", g2 - gen2), ("gen1Delta", g1 - gen1), ("gen0Delta", g0 - gen0), ("pauseMsInInterval", Math.Round(pauseDelta)),
                ("lastGcGeneration", info.Generation), ("lastGcPauseMs", info.PauseDurations.Length > 0 ? Math.Round(info.PauseDurations[0].TotalMilliseconds, 1) : null), ("heapMB", ManagedMb));
        gen0 = g0; gen1 = g1; gen2 = g2; lastPauseTicks = pause.Ticks;
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (GlobalMemoryStatusEx(ref memory))
        {
            sample["systemMemoryLoadPercent"] = memory.MemoryLoad;
            sample["systemAvailableMB"] = Mb((long)memory.AvailPhys); sample["systemTotalMB"] = Mb((long)memory.TotalPhys);
            sample["pageFileUsedMB"] = Mb((long)(memory.TotalPageFile - memory.AvailPageFile)); sample["pageFileTotalMB"] = Mb((long)memory.TotalPageFile);
        }
        // Foundry Whisper runs inside this process now; the external-service figure stays only for an out-of-process Foundry.
        if (sampleCounter++ % 6 == 0) foundryMb = ForeignModelMemory();
        sample["foundryServiceMB"] = foundryMb;
        sample["foundryInProcess"] = foundryMb <= 0;
        var latency = Interlocked.Exchange(ref maxLatencyTicks, 0);
        sample["uiHeartbeatLatencyMaxMs"] = Math.Round(latency * 1000.0 / Stopwatch.Frequency, 1);
        sample["uiHangsTotal"] = HangCount;
        try { if (Gauges?.Invoke() is { } gauges) foreach (var pair in gauges) sample[pair.Key] = pair.Value; } catch { }
        pending.Enqueue(sample);
    }

    // Foundry Local runs the Whisper model in its own service process; its working set is the model memory outside this process.
    private static double ForeignModelMemory()
    {
        double total = 0;
        foreach (var p in Process.GetProcesses())
        {
            try { if (p.ProcessName.Contains("Inference.Service", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Contains("foundry", StringComparison.OrdinalIgnoreCase)) total += Mb(p.WorkingSet64); }
            catch { }
            finally { p.Dispose(); }
        }
        return Math.Round(total, 1);
    }

    private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

    /// <summary>Writes queued records to today's file; skipped when the file exceeds its 40 MB cap, and requeued on a transient IO error.</summary>
    public void Flush()
    {
        if (pending.IsEmpty) return;
        var lines = new List<string>();
        while (pending.TryDequeue(out var e)) lines.Add(JsonSerializer.Serialize(e));
        lock (fileLock)
        {
            try
            {
                var path = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl");
                if (File.Exists(path) && new FileInfo(path).Length > DayFileCapBytes) return;
                File.AppendAllLines(path, lines);
                if (DateTime.UtcNow - lastPrune > TimeSpan.FromHours(1)) Prune();
            }
            catch (IOException) { Requeue(lines); }
            catch (UnauthorizedAccessException) { Requeue(lines); }
        }
    }

    // A transient sharing violation (a reader holding the day file) must not lose records; they go back for the next flush.
    private void Requeue(List<string> lines)
    {
        foreach (var line in lines)
            if (pending.Count < 5000 && JsonSerializer.Deserialize<Dictionary<string, object?>>(line) is { } e) pending.Enqueue(e);
    }

    // 7 days and a 100 MB total; the oldest files go first.
    /// <summary>Deletes files older than the retention window, then oldest files until the total is within <paramref name="capBytes"/> (default <see cref="SizeCapBytes"/>).</summary>
    public void Prune(long? capBytes = null, DateTime? now = null)
    {
        lastPrune = DateTime.UtcNow;
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.jsonl").OrderBy(f => f.Name).ToList();
            var cutoff = (now ?? DateTime.Now).Date.AddDays(-RetentionDays);
            foreach (var f in files.ToList())
                if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day < cutoff)
                { f.Delete(); files.Remove(f); }
            var cap = capBytes ?? SizeCapBytes;
            var total = files.Sum(f => f.Length);
            foreach (var f in files) { if (total <= cap) break; total -= f.Length; f.Delete(); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Short summary for app-status.json.
    /// <summary>Summary object of hang counts and memory figures for the status file.</summary>
    public object Summary() => new { hangCount = HangCount, longestHangMs = Math.Round(LongestHangMs), lastHangCause = LastHangCause, workingSetMB = WorkingSetMb, privateMB = PrivateMb, managedHeapMB = ManagedMb };

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
}
