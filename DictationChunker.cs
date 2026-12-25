// Splits long dictation audio at quiet points so Whisper (Foundry Local) transcribes all of it, not just the first ~30 s.
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MyDot;

// Whisper encodes a fixed 30 s window; Foundry Local silently transcribes only the first ~30 s of a longer file.
// Long dictation is therefore split at the quietest points and each chunk transcribed on its own.
/// <summary>Plans and performs chunked transcription of recordings longer than one Whisper window.</summary>
internal static class DictationChunker
{
    /// <summary>Sample rate in Hz of the mono audio used for chunk planning and written chunks.</summary>
    public const int SampleRate = 16000;
    /// <summary>Longest recording that is transcribed in a single piece without chunking.</summary>
    public static readonly TimeSpan SingleWindow = TimeSpan.FromSeconds(28);
    private static readonly int SearchFrom = 14 * SampleRate, SearchTo = 26 * SampleRate, Smooth = SampleRate / 10;

    /// <summary>Returns sample offsets at which to cut so no chunk exceeds 26 s; each cut sits in the quietest 100 ms window between 14 and 26 s into the chunk.</summary>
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

    /// <summary>Reads an audio file, resampling to 16 kHz and averaging channels to mono 16-bit samples.</summary>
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

    /// <summary>Transcribes a recording of any length by passing it, or temporary WAV chunks next to it (deleted afterwards), to <paramref name="one"/>; non-empty results are joined with spaces.</summary>
    /// <param name="one">Transcribes a single window of at most about 28 s.</param>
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
