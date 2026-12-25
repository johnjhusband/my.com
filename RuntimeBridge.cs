// Starts and talks to the Node runtime host (runtime\host.mjs): JSON-lines over stdin/stdout, with stderr kept for failure reports.
using System.Diagnostics;
using System.Text.Json;
using System.Text;

namespace MyDot;

/// <summary>Owns the Node runtime host child process. Raises events for each JSON message and on failure, and sends JSON commands; the child is tied to a job object so it dies with the app.</summary>
internal sealed class RuntimeBridge : IAsyncDisposable
{
    private readonly string root;
    private Process? process;
    private ChildProcessJob? job;
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly Queue<string> errors = new();
    /// <summary>Raised (on a background thread) for each JSON line the runtime writes to stdout.</summary>
    public event Action<JsonElement>? Message;
    /// <summary>Raised on invalid protocol data or when the runtime exits, including its last few stderr lines.</summary>
    public event Action<string>? Failed;
    /// <summary>True while the runtime process is running.</summary>
    public bool IsRunning => process is { HasExited: false };
    /// <summary>Process id of the running runtime, or null when not running.</summary>
    public int? ProcessId { get { try { return process is { HasExited: false } ? process.Id : null; } catch { return null; } } }
    public RuntimeBridge(string root) { this.root = root; }

    /// <summary>Launches node.exe with runtime\host.mjs and the project root; throws if already running.</summary>
    public void Start()
    {
        if (IsRunning) throw new InvalidOperationException("Runtime already running.");
        errors.Clear();
        var info = new ProcessStartInfo("node.exe")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(Path.Combine(root, "runtime", "host.mjs"));
        info.ArgumentList.Add(root);
        info.Environment["MYDOT_EDITION"] = Edition.Current.Id;
        job = new ChildProcessJob();
        process = new Process { StartInfo = info, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.Length > 4_000_000) { Failed?.Invoke("Runtime returned an oversized protocol line."); return; }
            try
            {
                using var json = JsonDocument.Parse(e.Data);
                if (json.RootElement.ValueKind != JsonValueKind.Object) { Failed?.Invoke("Runtime returned invalid protocol data."); return; }
                Message?.Invoke(json.RootElement.Clone());
            }
            catch (JsonException) { Failed?.Invoke("Runtime returned invalid protocol data."); }
            catch (Exception error) { Failed?.Invoke("Runtime message handler failed: " + error.GetType().Name); }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (errors) { errors.Enqueue(e.Data); while (errors.Count > 10) errors.Dequeue(); }
        };
        process.Exited += (_, _) =>
        {
            string detail;
            lock (errors) detail = string.Join(Environment.NewLine, errors);
            Failed?.Invoke($"{Edition.Current.EngineLabel} runtime stopped." + (detail.Length > 0 ? Environment.NewLine + detail : ""));
        };
        var started = false;
        try
        {
            started = process.Start();
            job.Attach(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            if (started && !process.HasExited) process.Kill(true);
            job.Dispose();
            throw;
        }
    }

    /// <summary>Writes one JSON command line to the runtime; writes are serialized and slow sends are reported to telemetry. Throws if the runtime is not running.</summary>
    public async Task SendAsync(object command)
    {
        await writes.WaitAsync();
        var clock = Stopwatch.StartNew();
        try
        {
            if (process == null || process.HasExited) throw new InvalidOperationException($"{Edition.Current.EngineLabel} runtime is not running.");
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(command));
            await process.StandardInput.FlushAsync();
        }
        finally { writes.Release(); Telemetry.Current?.SlowCall("bridge-send", clock.Elapsed.TotalMilliseconds); }
    }

    /// <summary>Asks the runtime to shut down, waits up to 8 seconds, then kills its process tree and releases resources.</summary>
    public async ValueTask DisposeAsync()
    {
        if (process is { HasExited: false })
        {
            try { await SendAsync(new { type = "shutdown" }); }
            catch (IOException) { }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (TimeoutException) { if (!process.HasExited) process.Kill(true); }
        }
        job?.Dispose();
        process?.Dispose();
        process = null;
        job = null;
    }
}
