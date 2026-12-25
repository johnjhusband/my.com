// Command-line speech check: transcribes synthetic (SAPI) audio with the chosen Whisper profile(s) and writes data\speech-check.json.
// Never opens the microphone.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MyDot;

/// <summary>Self-check harness that verifies speech recognition end to end using generated audio.</summary>
internal static class SpeechChecks
{
    /// <summary>Runs the check and returns 0 on success, 1 on failure; supports <c>--speech-option &lt;id&gt;</c> and <c>--all-speech</c>.</summary>
    public static async Task<int> RunAsync(string root, string[] args)
    {
        var prefix = Path.Combine(root, "data", $"speech-check-{Environment.ProcessId}");
        var temporary = new List<string>();
        var results = new List<object>();
        var success = true;
        var complete = false;
        try
        {
            var optionIndex = Array.IndexOf(args, "--speech-option");
            if (optionIndex >= 0 && optionIndex + 1 == args.Length)
                throw new ArgumentException("--speech-option requires a profile ID.");
            var selected = optionIndex >= 0 ? SpeechProfiles.Get(args[optionIndex + 1]) : SpeechProfiles.Load(root);
            var profiles = args.Contains("--all-speech") ? SpeechProfiles.All : new[] { selected };
            var fixtures = new[]
            {
                (Text: "Hello computer. Please calculate seventeen times twenty three.", Words: new[] { "calculate", "computer" }),
                (Text: "Open Microsoft Teams and find my meeting notes about Azure.", Words: new[] { "teams", "meeting", "azure" })
            };
            for (var index = 0; index < fixtures.Length; index++)
            {
                var path = $"{prefix}-{index}.wav";
                temporary.Add(path);
                Synthesize(fixtures[index].Text, path);
            }
            var silence = prefix + "-silence.wav";
            temporary.Add(silence);
            using (var output = new WaveFileWriter(silence, new WaveFormat(16000, 16, 1)))
                output.Write(new byte[64000], 0, 64000);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
            await using var speech = new LocalSpeech(root);
            foreach (var profile in profiles)
            {
                try
                {
                    var loadWatch = Stopwatch.StartNew();
                    await speech.InitializeAsync(Console.WriteLine, timeout.Token, profile);
                    loadWatch.Stop();
                    for (var index = 0; index < fixtures.Length; index++)
                    {
                        var watch = Stopwatch.StartNew();
                        var text = await speech.TranscribeAsync(temporary[index], timeout.Token);
                        watch.Stop();
                        var passed = fixtures[index].Words.All(word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
                        success &= passed;
                        results.Add(new { profile = profile.Id, fixture = index, passed, text,
                            recognitionMilliseconds = watch.ElapsedMilliseconds, loadMilliseconds = loadWatch.ElapsedMilliseconds });
                        WriteReport();
                    }
                    var silentText = await speech.TranscribeAsync(silence, timeout.Token);
                    if (silentText.Length != 0) throw new Exception("Silence produced a transcript.");
                    using var cancelled = new CancellationTokenSource();
                    cancelled.Cancel();
                    try
                    {
                        await speech.TranscribeAsync(temporary[0], cancelled.Token);
                        throw new Exception("Cancelled transcription was accepted.");
                    }
                    catch (OperationCanceledException) { }
                    if (!speech.Ready) throw new Exception("Cancellation invalidated the loaded model.");
                    results.Add(new { profile = profile.Id, passed = true, silenceAndCancellation = true });
                }
                catch (Exception e)
                {
                    success = false;
                    results.Add(new { profile = profile.Id, passed = false, error = e.ToString() });
                }
                WriteReport();
            }
            if (args.Contains("--all-speech"))
            {
                await speech.InitializeAsync(Console.WriteLine, timeout.Token, selected);
                var text = await speech.TranscribeAsync(temporary[1], timeout.Token);
                var passed = text.Contains("teams", StringComparison.OrdinalIgnoreCase);
                success &= passed;
                results.Add(new { profile = selected.Id, passed, switchBack = true, text });
            }
            complete = true;
        }
        catch (Exception e)
        {
            success = false;
            complete = true;
            results.Add(new { passed = false, error = e.ToString() });
        }
        finally
        {
            foreach (var path in temporary)
                try { if (File.Exists(path)) File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { WriteReport(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return success ? 0 : 1;

        void WriteReport() => File.WriteAllText(Path.Combine(root, "data", "speech-check.json"),
            JsonSerializer.Serialize(new { success, complete, microphoneOpened = false, syntheticAudio = true,
                timestamp = DateTimeOffset.UtcNow, results }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void Synthesize(string text, string path)
    {
        var source = path + ".source.wav";
        object? voice = null, stream = null;
        try
        {
            voice = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpVoice")!);
            stream = Activator.CreateInstance(Type.GetTypeFromProgID("SAPI.SpFileStream")!);
            dynamic output = stream!;
            output.Open(source, 3, false);
            dynamic speaker = voice!;
            speaker.AudioOutputStream = output;
            speaker.Speak(text, 0);
            output.Close();
            using var input = new AudioFileReader(source);
            ISampleProvider samples = input;
            if (samples.WaveFormat.Channels == 2) samples = new StereoToMonoSampleProvider(samples);
            if (samples.WaveFormat.Channels != 1) throw new InvalidDataException("Expected mono or stereo speech.");
            if (samples.WaveFormat.SampleRate != 16000) samples = new WdlResamplingSampleProvider(samples, 16000);
            WaveFileWriter.CreateWaveFile16(path, samples);
        }
        finally
        {
            if (stream != null) Marshal.FinalReleaseComObject(stream);
            if (voice != null) Marshal.FinalReleaseComObject(voice);
            if (File.Exists(source)) File.Delete(source);
        }
    }
}
