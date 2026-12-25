// Out-of-process private-information model: the GLiNER model runs in a separate "myDot.exe --privacy-helper" process so a native ONNX Runtime crash cannot take the app down.
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MyDot;

/// <summary>
/// The helper process side. Started as <c>myDot.exe --privacy-helper &lt;model.onnx&gt; &lt;tokenizer.json&gt;</c>; it never opens a window, the microphone or the network.
/// Protocol (one JSON object per line, UTF-8): the helper writes <c>{"ready":true}</c> once the model is loaded (or <c>{"error":"..."}</c> and exits), then answers each stdin line
/// <c>{"text":"..."}</c> with <c>{"spans":[{"start":0,"length":3,"label":"email","score":0.9}]}</c> or <c>{"error":"..."}</c>. It exits when stdin closes, so it cannot outlive the app.
/// </summary>
internal static class PrivacyHelper
{
    private const int MaxRequestChars = 4_000_000;

    /// <summary>Runs the helper loop until stdin closes. Returns the exit code (0 normal, 2 when the model could not be loaded or the arguments are wrong).</summary>
    public static int Run(string[] args)
    {
        var at = Array.IndexOf(args, "--privacy-helper");
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        GlinerModel model;
        try
        {
            if (at < 0 || at + 2 >= args.Length || !File.Exists(args[at + 1]) || !File.Exists(args[at + 2])) throw new FileNotFoundException("The model files were not found.");
            model = new GlinerModel(args[at + 1], args[at + 2]);
        }
        catch (Exception e)
        {
            output.WriteLine(JsonSerializer.Serialize(new { error = $"{e.GetType().Name}: {e.Message}" }));
            return 2;
        }
        using (model)
        {
            output.WriteLine("{\"ready\":true}");
            string? line;
            while ((line = input.ReadLine()) != null)
            {
                try
                {
                    using var request = JsonDocument.Parse(line);
                    var text = request.RootElement.GetProperty("text").GetString() ?? "";
                    if (text.Length > MaxRequestChars) throw new InvalidDataException("The text is too long to check.");
                    var spans = model.Find(text).Select(s => new { start = s.Start, length = s.Length, label = s.Label, score = s.Score });
                    output.WriteLine(JsonSerializer.Serialize(new { spans }));
                }
                catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
                {
                    output.WriteLine(JsonSerializer.Serialize(new { error = $"{e.GetType().Name}: {e.Message}" }));
                }
            }
        }
        return 0;
    }
}

/// <summary>
/// The app side: starts the helper process and talks to it over its standard streams. If the helper crashes, hangs past a timeout or is killed, <see cref="Find"/> throws and the app carries on;
/// the next use starts a fresh helper. Memory is returned to the system whenever the helper exits.
/// </summary>
internal sealed class GlinerProcess : ISpanFinder
{
    private readonly Process process;
    private readonly StreamWriter input;
    private readonly StreamReader output;
    private readonly object gate = new();

    /// <summary>Starts myDot itself in helper mode for the given model files and waits up to <paramref name="readyTimeout"/> for it to report the model loaded; throws (and stops the helper) otherwise.</summary>
    public GlinerProcess(string modelPath, string tokenizerPath, TimeSpan readyTimeout)
        : this(HelperStartInfo(modelPath, tokenizerPath), readyTimeout) { }

    /// <summary>Starts the given executable as the helper (self-tests use a stand-in that speaks the same protocol).</summary>
    internal GlinerProcess(ProcessStartInfo start, TimeSpan readyTimeout)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = start.StandardOutputEncoding = new UTF8Encoding(false);
        process = Process.Start(start) ?? throw new IOException("The privacy helper did not start.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        input = process.StandardInput;
        output = process.StandardOutput;
        try
        {
            var first = Task.Run(output.ReadLine).WaitAsync(readyTimeout).GetAwaiter().GetResult();
            if (first == null) throw new IOException("The privacy helper stopped while loading the model.");
            using var doc = JsonDocument.Parse(first);
            if (doc.RootElement.TryGetProperty("error", out var error)) throw new IOException("The privacy helper could not load the model: " + error.GetString());
            if (!doc.RootElement.TryGetProperty("ready", out _)) throw new IOException("The privacy helper gave an unexpected reply.");
        }
        catch (TimeoutException) { Kill(); throw new TimeoutException($"The privacy model did not load within {readyTimeout.TotalSeconds:0} seconds."); }
        catch { Kill(); throw; }
    }

    /// <summary>False once the helper process has exited (crashed, killed or stopped).</summary>
    public bool IsAlive => !process.HasExited;

    /// <summary>Private memory of the helper process in bytes (0 when it is gone); the app's own memory is unaffected.</summary>
    public long PrivateBytes
    {
        get { try { process.Refresh(); return process.HasExited ? 0 : process.PrivateMemorySize64; } catch (InvalidOperationException) { return 0; } }
    }

    private static ProcessStartInfo HelperStartInfo(string modelPath, string tokenizerPath)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("The app path is unknown."));
        start.ArgumentList.Add("--privacy-helper");
        start.ArgumentList.Add(modelPath);
        start.ArgumentList.Add(tokenizerPath);
        return start;
    }

    /// <summary>Sends the text to the helper and returns its spans. Throws when the helper reports an error, stops, or is cancelled.</summary>
    public IReadOnlyList<PrivateSpan> Find(string text)
    {
        lock (gate)
        {
            try
            {
                input.WriteLine(JsonSerializer.Serialize(new { text }));
                input.Flush();
                var reply = output.ReadLine();
                if (reply == null) throw new IOException("The privacy helper stopped before it answered.");
                using var doc = JsonDocument.Parse(reply);
                if (doc.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException("The privacy helper reported: " + error.GetString());
                var spans = new List<PrivateSpan>();
                foreach (var s in doc.RootElement.GetProperty("spans").EnumerateArray())
                    spans.Add(new PrivateSpan(s.GetProperty("start").GetInt32(), s.GetProperty("length").GetInt32(), s.GetProperty("label").GetString() ?? "", s.GetProperty("score").GetSingle()));
                return spans;
            }
            catch (Exception e) when (e is ObjectDisposedException or IOException)
            {
                throw new IOException("The privacy helper stopped before it answered.", e);
            }
        }
    }

    /// <summary>Stops a running check by ending the helper process.</summary>
    public void Cancel() => Kill();

    /// <summary>Ends the helper process and releases its streams.</summary>
    public void Dispose()
    {
        Kill();
        process.Dispose();
    }

    private void Kill()
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
