namespace MyDot;

internal sealed record SpeechSegment(short[] Samples, int SpeechFrames)
{
    public TimeSpan Duration => TimeSpan.FromSeconds(Samples.Length / (double)EnergyVad.SampleRate);
}

// Energy voice-activity detector with an adaptive noise floor, onset confirmation and hangover.
// Keyboard clicks are short bursts: they cannot satisfy the onset rule (8 of the last 12 frames loud) and
// do not extend the hangover (only runs of 4+ loud frames do). Pure and self-tested on synthetic audio.
internal sealed class EnergyVad
{
    public const int SampleRate = 16000;
    public const int FrameSamples = 320; // 20 ms
    public static readonly TimeSpan Hangover = TimeSpan.FromMilliseconds(600); // silence that ends a segment
    private const int OnsetWindow = 12, OnsetNeeded = 8, PreRollFrames = 16, SustainRun = 4;
    private const int HangoverFrames = 30, KeepTailFrames = 10, MaxFrames = 750, MinSpeechFrames = 20;
    private const double MinThresholdDb = -52, MarginDb = 9, MinVoicedFraction = 0.25;

    private readonly byte[] partial = new byte[FrameSamples * 2];
    private int partialBytes;
    private readonly Queue<short[]> preRoll = new();
    private readonly Queue<bool> recent = new();
    private List<short[]>? frames;
    private int speechFrames, silence, run, relRun;
    private double peakDb;
    private const double RelativeDb = 20, PeakDecayDb = 0.02; // decay is per 20 ms frame (1 dB/s)
    private double floorDb = -65;

    public bool InSpeech => frames != null;
    public double NoiseFloorDb => floorDb;
    public double ThresholdDb => Math.Max(MinThresholdDb, floorDb + MarginDb);

    public void Reset()
    {
        partialBytes = 0; preRoll.Clear(); recent.Clear(); frames = null; speechFrames = silence = run = 0;
    }

    // Feeds little-endian 16-bit mono PCM and returns any segments that completed.
    public List<SpeechSegment> Feed(ReadOnlySpan<byte> pcm)
    {
        var done = new List<SpeechSegment>();
        var index = 0;
        while (index < pcm.Length)
        {
            var take = Math.Min(partial.Length - partialBytes, pcm.Length - index);
            pcm.Slice(index, take).CopyTo(partial.AsSpan(partialBytes));
            partialBytes += take; index += take;
            if (partialBytes < partial.Length) continue;
            partialBytes = 0;
            var frame = new short[FrameSamples];
            Buffer.BlockCopy(partial, 0, frame, 0, partial.Length);
            Step(frame, done);
        }
        return done;
    }

    private static double LevelDb(short[] frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += (double)s * s;
        var rms = Math.Sqrt(sum / frame.Length) / 32768.0;
        return rms <= 1e-6 ? -120 : 20 * Math.Log10(rms);
    }

    private void Step(short[] frame, List<SpeechSegment> done)
    {
        var level = LevelDb(frame);
        var loud = level > ThresholdDb;
        run = loud ? run + 1 : 0;
        if (!loud && frames == null) floorDb = level < floorDb ? floorDb * 0.9 + level * 0.1 : floorDb + (level - floorDb) * 0.01;
        else if (!loud) floorDb += (level - floorDb) * 0.002;

        if (frames == null)
        {
            preRoll.Enqueue(frame);
            while (preRoll.Count > PreRollFrames) preRoll.Dequeue();
            recent.Enqueue(loud);
            while (recent.Count > OnsetWindow) recent.Dequeue();
            if (loud && recent.Count(x => x) >= OnsetNeeded)
            {
                frames = new List<short[]>(preRoll);
                peakDb = level; relRun = run;
                speechFrames = recent.Count(x => x);
                silence = 0;
                recent.Clear();
            }
            return;
        }

        frames.Add(frame);
        if (loud) speechFrames++;
        // End-of-speech signal: a frame only counts as speech while it is within RelativeDb of the segment's recent speech peak,
        // so steady room noise (which is "loud" against a floor it never gets to adapt to) cannot hold a segment open.
        peakDb = Math.Max(level, peakDb - PeakDecayDb);
        relRun = level > Math.Max(ThresholdDb, peakDb - RelativeDb) ? relRun + 1 : 0;
        if (relRun >= SustainRun) silence = 0; else silence++;
        if (silence >= HangoverFrames) Finish(done, trimTail: true);
        else if (frames.Count >= MaxFrames) Finish(done, trimTail: false);
    }

    private void Finish(List<SpeechSegment> done, bool trimTail)
    {
        var list = frames!;
        frames = null;
        var kept = trimTail && silence > KeepTailFrames ? list.Count - (silence - KeepTailFrames) : list.Count;
        var voiced = Math.Min(speechFrames, kept);
        if (voiced >= MinSpeechFrames && voiced / (double)kept >= MinVoicedFraction)
        {
            var samples = new short[kept * FrameSamples];
            for (var i = 0; i < kept; i++) Buffer.BlockCopy(list[i], 0, samples, i * FrameSamples * 2, FrameSamples * 2);
            done.Add(new SpeechSegment(samples, voiced));
        }
        speechFrames = silence = 0; run = 0; preRoll.Clear(); recent.Clear();
    }
}
