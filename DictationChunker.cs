using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MyDot;

// Whisper encodes a fixed 30 s window; Foundry Local silently transcribes only the first ~30 s of a longer file.
// Long dictation is therefore split at the quietest points and each chunk transcribed on its own.
internal static class DictationChunker
{
    public const int SampleRate = 16000;
    public static readonly TimeSpan SingleWindow = TimeSpan.FromSeconds(28);
    private static readonly int SearchFrom = 14 * SampleRate, SearchTo = 26 * SampleRate, Smooth = SampleRate / 10;

    // Cut points (exclusive end offsets) so no chunk exceeds 26 s; each cut sits in the quietest 100 ms of 14-26 s.
    public static List<int> PlanCuts(short[] samples)
    {
        var cuts = new List<int>();
        var start = 0;
        while (samples.Length - start > SingleWindow.TotalSeconds * SampleRate)
        {
            var best = start + SearchTo;
            var bestEnergy = double.MaxValue;
            for (var at = start + SearchFrom; at + Smooth <= start + SearchTo; at += Smooth / 2)
            {
                double sum = 0;
                for (var i = at; i < at + Smooth; i++) sum += (double)samples[i] * samples[i];
                if (sum < bestEnergy) { bestEnergy = sum; best = at + Smooth / 2; }
            }
            cuts.Add(best);
            start = best;
        }
        return cuts;
    }

    internal static short[] ReadMono16k(string path)
    {
        using var reader = new AudioFileReader(path);
        ISampleProvider source = reader;
        if (reader.WaveFormat.SampleRate != SampleRate) source = new WdlResamplingSampleProvider(source, SampleRate);
        var channels = source.WaveFormat.Channels;
        var result = new List<short>();
        var buffer = new float[SampleRate * channels];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            for (var i = 0; i + channels <= read; i += channels)
            {
                float sum = 0;
                for (var c = 0; c < channels; c++) sum += buffer[i + c];
                result.Add((short)Math.Clamp(sum / channels * 32767f, short.MinValue, short.MaxValue));
            }
        return result.ToArray();
    }

    // Transcribes a recording of any length through 'one', which handles a single window of at most ~28 s.
    public static async Task<string> TranscribeAsync(string path, Func<string, Task<string>> one, CancellationToken token)
    {
        TimeSpan length;
        using (var probe = new AudioFileReader(path)) length = probe.TotalTime;
        if (length <= SingleWindow) return await one(path);
        var samples = ReadMono16k(path);
        var edges = new List<int> { 0 };
        edges.AddRange(PlanCuts(samples));
        edges.Add(samples.Length);
        var parts = new List<string>();
        for (var i = 0; i + 1 < edges.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var chunk = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-part{i}.wav");
            try
            {
                using (var writer = new WaveFileWriter(chunk, new WaveFormat(SampleRate, 16, 1)))
                {
                    var bytes = new byte[(edges[i + 1] - edges[i]) * 2];
                    Buffer.BlockCopy(samples, edges[i] * 2, bytes, 0, bytes.Length);
                    writer.Write(bytes, 0, bytes.Length);
                }
                var text = (await one(chunk)).Trim();
                if (text.Length > 0) parts.Add(text);
            }
            finally { try { File.Delete(chunk); } catch (IOException) { } }
        }
        return string.Join(" ", parts);
    }
}
