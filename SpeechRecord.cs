using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MyDot;

// Guided recording for the Parakeet vs Whisper test: shows one sentence at a time, records the reading from the default microphone
// to NN.wav (16 kHz mono 16-bit) plus NN.txt holding the sentence, then moves on. Run only by the user (--speech-record); nothing
// else opens the microphone for this, and the files never leave data\speech-test.
internal static class SpeechRecord
{
    [DllImport("kernel32.dll")] private static extern bool AllocConsole();

    public static string DefaultFolder(string root) => Path.Combine(root, "data", "speech-test");

    public static List<string> ParseSentences(IEnumerable<string> lines) =>
        lines.Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    public static string ClipName(int index) => (index + 1).ToString("000");

    public static void WriteClip(string folder, int index, byte[] pcm16kMono, string sentence)
    {
        Directory.CreateDirectory(folder);
        var wav = Path.Combine(folder, ClipName(index) + ".wav");
        using (var writer = new WaveFileWriter(wav, new WaveFormat(16000, 16, 1))) writer.Write(pcm16kMono, 0, pcm16kMono.Length);
        File.WriteAllText(Path.Combine(folder, ClipName(index) + ".txt"), sentence);
    }

    // myDot.exe --speech-record [sentences.txt] [--out <folder>] [--redo]
    public static int RunCommand(string root, string[] args)
    {
        var at = Array.IndexOf(args, "--speech-record");
        var file = at + 1 < args.Length && !args[at + 1].StartsWith("--") ? args[at + 1] : Path.Combine(root, "tests", "speech-test-sentences.txt");
        string Option(string name, string fallback) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
        var folder = Path.GetFullPath(Option("--out", DefaultFolder(root)));
        var redo = args.Contains("--redo");
        if (!File.Exists(file)) { Console.Error.WriteLine("Sentence file not found: " + file); return 2; }
        var sentences = ParseSentences(File.ReadAllLines(file));
        if (sentences.Count == 0) { Console.Error.WriteLine("No sentences in " + file); return 2; }
        if (!Console.IsOutputRedirected) { try { AllocConsole(); Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true }); Console.SetIn(new StreamReader(Console.OpenStandardInput())); } catch { } }
        Console.WriteLine($"myDot speech test: {sentences.Count} sentences. Read each one aloud at a normal pace and volume.");
        Console.WriteLine("Audio is saved only on this computer in: " + folder);
        Console.WriteLine("Enter = start / stop recording.  s = skip sentence.  q = quit (you can resume later).");
        Console.WriteLine();
        Directory.CreateDirectory(folder);
        for (var i = 0; i < sentences.Count; i++)
        {
            if (!redo && File.Exists(Path.Combine(folder, ClipName(i) + ".wav"))) continue;
            while (true)
            {
                Console.WriteLine($"[{i + 1}/{sentences.Count}]  {sentences[i]}");
                Console.Write("Press Enter, then read it aloud...");
                var answer = (Console.ReadLine() ?? "q").Trim().ToLowerInvariant();
                if (answer == "q") { Console.WriteLine("Stopped. Run the same command again to continue."); return 0; }
                if (answer == "s") break;
                using var buffer = new MemoryStream();
                using var input = new WaveInEvent { WaveFormat = new WaveFormat(16000, 16, 1), BufferMilliseconds = 50 };
                input.DataAvailable += (_, e) => { lock (buffer) buffer.Write(e.Buffer, 0, e.BytesRecorded); };
                try { input.StartRecording(); }
                catch (Exception e) { Console.Error.WriteLine("Cannot open the microphone: " + e.Message); return 1; }
                Console.Write("Recording... press Enter when finished.");
                Console.ReadLine();
                input.StopRecording();
                byte[] pcm; lock (buffer) pcm = buffer.ToArray();
                if (pcm.Length < 16000 * 2 / 2) { Console.WriteLine("That was very short; let's try again."); continue; }
                WriteClip(folder, i, pcm, sentences[i]);
                Console.Write($"Saved ({pcm.Length / 32000.0:0.0} s). Enter = next, r = record it again: ");
                if ((Console.ReadLine() ?? "").Trim().ToLowerInvariant() == "r") continue;
                break;
            }
            Console.WriteLine();
        }
        Console.WriteLine("All done. Now run the comparison: .\\Run-SpeechTest.ps1 -CompareOnly");
        return 0;
    }
}
