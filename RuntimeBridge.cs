using System.Diagnostics;
using System.Text.Json;
using System.Text;

namespace MyDot;

internal sealed class RuntimeBridge : IAsyncDisposable
{
    private readonly string root;
    private Process? process;
    private ChildProcessJob? job;
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly Queue<string> errors = new();
    public event Action<JsonElement>? Message;
    public event Action<string>? Failed;
    public bool IsRunning => process is { HasExited: false };
    public int? ProcessId { get { try { return process is { HasExited: false } ? process.Id : null; } catch { return null; } } }
    public RuntimeBridge(string root) { this.root = root; }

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
            try { using var json = JsonDocument.Parse(e.Data); Message?.Invoke(json.RootElement.Clone()); }
            catch (JsonException) { Failed?.Invoke("Runtime returned invalid protocol data."); }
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
