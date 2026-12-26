// Local private-information detector: the knowledgator GLiNER PII model (Apache-2.0) run with ONNX Runtime on the CPU. The app only runs it inside the helper process (PrivacyHelper.cs).
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MyDot;

/// <summary>A piece of text the model recognised as private: character range in the checked string, label and confidence.</summary>
internal sealed record PrivateSpan(int Start, int Length, string Label, float Score);

/// <summary>SentencePiece unigram tokenizer for the model's DeBERTa vocabulary (read from tokenizer.json), using the Viterbi best split.</summary>
internal sealed class GlinerTokenizer
{
    private const int UnknownId = 3;
    private readonly Dictionary<string, (int Id, float Score)> pieces = new(StringComparer.Ordinal);
    private readonly int maxPiece;
    private readonly float unknownScore;

    private GlinerTokenizer(Dictionary<string, (int, float)> vocabulary, float minScore)
    {
        pieces = vocabulary;
        maxPiece = vocabulary.Keys.Max(k => k.Length);
        unknownScore = minScore - 10;
    }

    /// <summary>Reads the unigram vocabulary from a Hugging Face tokenizer.json.</summary>
    public static GlinerTokenizer Load(string tokenizerJson)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(tokenizerJson));
        var vocab = new Dictionary<string, (int, float)>(StringComparer.Ordinal);
        var min = 0f;
        var id = 0;
        foreach (var entry in doc.RootElement.GetProperty("model").GetProperty("vocab").EnumerateArray())
        {
            var score = (float)entry[1].GetDouble();
            // Ids 0-3 are the special tokens; literal text such as "[CLS]" must not turn into one.
            if (id >= 4) { vocab[entry[0].GetString()!] = (id, score); min = Math.Min(min, score); }
            id++;
        }
        return new GlinerTokenizer(vocab, min);
    }

    /// <summary>Token ids of one word (the word gets the leading "▁" marker, as the model's pre-tokenizer does).</summary>
    public int[] EncodeWord(string word)
    {
        var s = "\u2581" + word.Normalize(NormalizationForm.FormKC);
        var best = new float[s.Length + 1];
        var from = new int[s.Length + 1];
        var id = new int[s.Length + 1];
        Array.Fill(best, float.NegativeInfinity);
        best[0] = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (float.IsNegativeInfinity(best[i])) continue;
            var matched = false;
            for (var len = 1; len <= Math.Min(maxPiece, s.Length - i); len++)
                if (pieces.TryGetValue(s.Substring(i, len), out var p))
                {
                    matched = true;
                    if (best[i] + p.Score > best[i + len]) { best[i + len] = best[i] + p.Score; from[i + len] = i; id[i + len] = p.Id; }
                }
            if (matched) continue;
            var step = char.IsHighSurrogate(s[i]) && i + 1 < s.Length ? 2 : 1;
            if (best[i] + unknownScore > best[i + step]) { best[i + step] = best[i] + unknownScore; from[i + step] = i; id[i + step] = UnknownId; }
        }
        var result = new List<int>();
        for (var at = s.Length; at > 0; at = from[at])
            if (!(id[at] == UnknownId && result.Count > 0 && result[^1] == UnknownId)) result.Add(id[at]);
        result.Reverse();
        return [.. result];
    }
}

/// <summary>Something that finds private spans in text and can be told to stop; the GLiNER model, or a fake in self-tests.</summary>
internal interface ISpanFinder : IDisposable
{
    /// <summary>Finds private spans in the text.</summary>
    IReadOnlyList<PrivateSpan> Find(string text);
    /// <summary>Asks a running <see cref="Find"/> to stop.</summary>
    void Cancel();
    /// <summary>False once the finder can no longer be used (its helper process ended) and must be replaced by a fresh one.</summary>
    bool IsAlive => true;
    /// <summary>Private memory held by the finder outside the app's own process, in bytes (0 when unknown).</summary>
    long PrivateBytes => 0;
}

/// <summary>The GLiNER PII model: loads the quantized ONNX graph on the CPU and finds private spans in text for a fixed label set.</summary>
internal sealed class GlinerModel : ISpanFinder
{
    /// <summary>Entity labels asked for, in model order, and the placeholder text each is replaced with.</summary>
    public static readonly (string Label, string Placeholder)[] Labels =
    {
        ("person", "[PERSON]"), ("email", "[EMAIL]"), ("phone number", "[PHONE]"), ("address", "[ADDRESS]"), ("password", "[PASSWORD]"),
        ("username", "[USERNAME]"), ("api key", "[API_KEY]"), ("access token", "[ACCESS_TOKEN]"), ("credit card number", "[CARD_NUMBER]"),
        ("cvv", "[CVV]"), ("credit card expiration date", "[CARD_EXPIRY]"), ("iban", "[IBAN]"), ("social security number", "[SSN]"),
        ("date of birth", "[DATE_OF_BIRTH]"), ("medication", "[MEDICATION]"), ("medical condition", "[MEDICAL_CONDITION]"), ("connection string secret", "[CONNECTION_SECRET]")
    };

    private const int ClsId = 1, SepId = 2, EntId = 128001, PromptSepId = 128002, MaxWidth = 12, WordsPerWindow = 250;
    private const float Threshold = 0.3f;
    private static readonly Regex Words = new(@"\w+(?:[-_]\w+)*|\S", RegexOptions.Compiled);

    private readonly InferenceSession session;
    private readonly GlinerTokenizer tokenizer;
    private readonly int[] prompt;
    private readonly RunOptions run = new();

    /// <summary>Loads the model and tokenizer; throws when either file is missing or unreadable.</summary>
    public GlinerModel(string modelPath, string tokenizerPath)
    {
        tokenizer = GlinerTokenizer.Load(tokenizerPath);
        var promptIds = new List<int>();
        foreach (var (label, _) in Labels)
        {
            promptIds.Add(EntId);
            foreach (var word in label.Split(' ')) promptIds.AddRange(tokenizer.EncodeWord(word));
        }
        promptIds.Add(PromptSepId);
        prompt = [.. promptIds];
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = 4 };
        session = new InferenceSession(modelPath, options);
    }

    /// <summary>Asks the running inference to stop (used on timeout); the next call starts fresh.</summary>
    public void Cancel() => run.Terminate = true;

    /// <summary>Finds private spans in <paramref name="text"/>. Long text is checked in windows of 250 words.</summary>
    public IReadOnlyList<PrivateSpan> Find(string text)
    {
        run.Terminate = false;
        var matches = Words.Matches(text);
        var spans = new List<PrivateSpan>();
        for (var from = 0; from < matches.Count; from += WordsPerWindow)
        {
            var count = Math.Min(WordsPerWindow, matches.Count - from);
            var window = new Match[count];
            for (var i = 0; i < count; i++) window[i] = matches[from + i];
            spans.AddRange(FindWindow(window));
        }
        return spans;
    }

    private List<PrivateSpan> FindWindow(Match[] words)
    {
        var n = words.Length;
        var ids = new List<long> { ClsId };
        ids.AddRange(prompt.Select(p => (long)p));
        var wordsMask = new List<long>(new long[ids.Count]);
        for (var w = 0; w < n; w++)
        {
            var wordIds = tokenizer.EncodeWord(words[w].Value);
            wordsMask.Add(w + 1);
            for (var k = 1; k < wordIds.Length; k++) wordsMask.Add(0);
            ids.AddRange(wordIds.Select(t => (long)t));
        }
        ids.Add(SepId); wordsMask.Add(0);
        var length = ids.Count;
        var spanIdx = new long[n * MaxWidth * 2];
        var spanMask = new bool[n * MaxWidth];
        for (var i = 0; i < n; i++)
            for (var j = 0; j < MaxWidth; j++)
            {
                var at = i * MaxWidth + j;
                spanIdx[at * 2] = i; spanIdx[at * 2 + 1] = i + j;
                spanMask[at] = i + j < n;
            }
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids.ToArray(), [1, length])),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(Enumerable.Repeat(1L, length).ToArray(), [1, length])),
            NamedOnnxValue.CreateFromTensor("words_mask", new DenseTensor<long>(wordsMask.ToArray(), [1, length])),
            NamedOnnxValue.CreateFromTensor("text_lengths", new DenseTensor<long>(new long[] { n }, [1, 1])),
            NamedOnnxValue.CreateFromTensor("span_idx", new DenseTensor<long>(spanIdx, [1, n * MaxWidth, 2])),
            NamedOnnxValue.CreateFromTensor("span_mask", new DenseTensor<bool>(spanMask, [1, n * MaxWidth]))
        };
        using var output = session.Run(inputs, session.OutputNames, run);
        var logits = output.First().AsTensor<float>();
        var found = new List<PrivateSpan>();
        for (var i = 0; i < n; i++)
            for (var j = 0; j < MaxWidth && i + j < n; j++)
                for (var c = 0; c < Labels.Length; c++)
                {
                    var score = 1f / (1f + MathF.Exp(-logits[0, i, j, c]));
                    if (Plausible(text: words, i, j, Labels[c].Label, score))
                        found.Add(new PrivateSpan(words[i].Index, words[i + j].Index + words[i + j].Length - words[i].Index, Labels[c].Label, score));
                }
        // Highest score first; a lower-scoring span that overlaps a kept one is dropped.
        var kept = new List<PrivateSpan>();
        foreach (var span in found.OrderByDescending(s => s.Score))
            if (!kept.Any(k => k.Start < span.Start + span.Length && span.Start < k.Start + k.Length)) kept.Add(span);
        return [.. kept.OrderBy(k => k.Start)];
    }

    // The model gives low scores to ordinary words ("I" as a person, "status" as a medical condition). A single word is only a private item when it is not a
    // pronoun or other common word, and the loosely defined labels need a higher score.
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "i", "me", "my", "mine", "myself", "we", "us", "our", "ours", "you", "your", "yours", "he", "him", "his", "she", "her", "hers", "it", "its", "they", "them", "their", "theirs",
        "this", "that", "these", "those", "who", "whom", "whose", "what", "which", "someone", "somebody", "anyone", "anybody", "everyone", "everybody", "nobody", "one",
        "the", "a", "an", "and", "or", "but", "not", "no", "yes", "ok", "okay", "hi", "hello", "hey", "thanks", "please", "status", "error", "install", "file", "files", "user", "name", "password", "email", "phone", "address", "token", "key"
    };
    private static readonly HashSet<string> SoftLabels = new(StringComparer.Ordinal) { "username", "medical condition", "medication", "person" };

    internal static bool Plausible(string[] wordsOfSpan, string label, float score)
    {
        if (score <= Threshold) return false;
        if (wordsOfSpan.Length == 1 && CommonWords.Contains(wordsOfSpan[0].Trim('\'', '’', '.', ',', ';', ':', '!', '?'))) return false;
        return !SoftLabels.Contains(label) || score >= (wordsOfSpan.Length == 1 && label != "person" ? 0.5f : 0.4f);
    }

    private static bool Plausible(Match[] text, int i, int j, string label, float score) =>
        Plausible(text.Skip(i).Take(j + 1).Select(m => m.Value).ToArray(), label, score);

    /// <summary>Releases the ONNX session and its memory.</summary>
    public void Dispose() { session.Dispose(); run.Dispose(); }
}
