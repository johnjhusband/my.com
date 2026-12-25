// Wake-name recognition and the live wake-state tracker for always-on listening.

using System.Text;

namespace MyDot;

/// <summary>A wake name found at the start of a segment; <c>Request</c> is the text after it and <c>End</c> is the index just past the name.</summary>
internal sealed record WakeMatch(string Name, string Request, int End = 0);
/// <summary>A wake name hit within a segment, with the request text and a short reason describing how it matched.</summary>
internal sealed record WakeHit(string Name, string Request, string Reason);

// Wake-name recognition at the START of a transcribed segment (Match) or of any sentence/clause (MatchAll). Pure and self-tested.
/// <summary>Stateless wake-name matcher. Non-default editions use exact names; the default edition uses a tolerant matcher for Whisper mis-hearings.</summary>
internal static class WakeWord
{
    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase) { "hey", "hi", "ok", "okay", "hello", "yo" };

    // Every wake name at the start of a sentence or clause. The request is the rest of that sentence; a bare name borrows the
    // next sentence. Merged utterances ("Of course, Anna. What time is it?") therefore still produce requests.
    /// <summary>Returns every wake hit at the start of a sentence or clause in <paramref name="text"/>; empty for blank input.</summary>
    public static List<WakeHit> MatchAll(string? text)
    {
        var hits = new List<WakeHit>();
        if (string.IsNullOrWhiteSpace(text)) return hits;
        var consumed = 0;
        foreach (var start in CandidateStarts(text))
        {
            if (start < consumed) continue;
            var match = Match(text[start..], start == 0);
            if (match == null) continue;
            var end = start + match.End;
            var sentenceEnd = SentenceEnd(text, end);
            var request = Clean(text[end..sentenceEnd]);
            consumed = sentenceEnd;
            if (request.Length == 0 && sentenceEnd < text.Length)
            {
                var from = sentenceEnd;
                while (from < text.Length && char.IsWhiteSpace(text[from])) from++;
                var nextEnd = SentenceEnd(text, from);
                var next = Clean(text[from..nextEnd]);
                if (next.Length > 0 && Match(next, false) == null) { request = next; consumed = nextEnd; }
            }
            var spoken = text[start..end].Trim();
            hits.Add(new WakeHit(match.Name, request, (start == 0 ? "segment-start:" : "sentence-start:") + spoken));
        }
        return hits;
    }

    private static string Clean(string value) => value.TrimStart(' ', '\t', ',', ':', ';', '.', '-', '!', '?', '…', '—', '–', '\r', '\n').Trim();

    private static int SentenceEnd(string text, int from)
    {
        for (var i = from; i < text.Length; i++)
            if (text[i] is '.' or '!' or '?' or '…') return i + 1;
        return text.Length;
    }

    private static IEnumerable<int> CandidateStarts(string text)
    {
        yield return 0;
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] is not ('.' or '!' or '?' or '…' or ',' or ';' or ':' or '\n')) continue;
            var j = i + 1;
            while (j < text.Length && !char.IsLetterOrDigit(text[j])) j++;
            if (j < text.Length && j > i) yield return j;
        }
    }

    /// <summary>Matches a wake name at the start of the whole segment (optionally after a filler such as "hey"); null if none.</summary>
    public static WakeMatch? Match(string? text) => Match(text, true);

    // Good-time (a mishearing of "Cortana,") is only trusted at the very start of a segment.
    private static WakeMatch? Match(string? text, bool segmentStart)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!Edition.Current.IsDefault) return EditionWake.Match(text);
        var words = Tokenize(text);
        var at = 0;
        if (words.Count > 1 && Fillers.Contains(words[0].Word)) at = 1;
        for (var pass = 0; pass < 2; pass++, at = 0)
        {
            if (at >= words.Count) continue;
            // Frequent Whisper mis-hearing of "Cortana," at the start of a segment.
            if (segmentStart && at + 1 < words.Count && words[at].Word.Equals("good", StringComparison.OrdinalIgnoreCase) && words[at + 1].Word.Equals("time", StringComparison.OrdinalIgnoreCase))
                return Build(text, "Cortana", words[at + 1].End);
            // Bare sound-alike of "Court" alone as its own sentence ("Court.", "Hi, Court."): arms the follow-up. Segment start only.
            if (segmentStart && BareWords.Contains(Plain(words[at].Word)) && BareEnds(text, words[at].End))
                return Build(text, "Cortana", words[at].End);
            // "<sounds like Court> Anna": Whisper varies the first word every time ("Port Anna", "Cort Anna", "Hort Anna").
            if (at + 1 < words.Count && AnnaWords.Contains(Plain(words[at + 1].Word)) && SoundsLikeCourt(Plain(words[at].Word)))
                return Build(text, "Cortana", words[at + 1].End);
            // One token ("Kortana") or two/three joined ("cor tana", "my dot", "of course anna").
            for (var take = 1; take <= 3 && at + take <= words.Count; take++)
            {
                var joined = string.Concat(words.Skip(at).Take(take).Select(w => w.Word));
                var name = Classify(joined, take);
                if (name == null && segmentStart && take == 2 && words[at].Word.Equals("good", StringComparison.OrdinalIgnoreCase) && TanaTail.IsMatch(words[at + 1].Word)) name = "Cortana";
                if (name == null) continue;
                return Build(text, name, words[at + take - 1].End);
            }
            if (at == 0) break;
        }
        return null;
    }

    /// <summary>Speech-recognition vocabulary hint for the current edition.</summary>
    public static string VocabularyPrompt => Edition.Current.VocabularyPrompt;

    private static readonly HashSet<string> AnnaWords = new() { "anna", "ana", "anah", "annah", "hanna", "hana" };
    private static readonly HashSet<string> BareWords = new() { "court", "cort", "cart", "port", "quart", "corn", "core", "kort", "caught", "cord", "hort" };
    private static readonly HashSet<string> CourtConfusions = new() { "port", "short", "sport", "cord", "call", "caught", "cort", "coat", "hurt", "cart", "quart", "corn", "core", "kort", "hort", "court", "cour" };
    private static readonly HashSet<string> NotCourt = new() { "your", "our", "out", "or", "are", "it", "at" };
    private static readonly string[] JoinedHeads = { "cor", "kor", "cort", "kort", "court", "cart", "quart", "port", "cord", "core", "corn", "hort", "caught" };
    private static readonly string[] JoinedTails = { "tana", "tona", "dana", "dona", "tanna", "anna", "ana" };

    private static string Plain(string word) => word.ToLowerInvariant().Replace("'", "").Replace("’", "");

    private static bool SoundsLikeCourt(string word) =>
        word.Length >= 3 && !NotCourt.Contains(word) && (CourtConfusions.Contains(word) || Distance(word, "court") <= 2);

    private static bool BareEnds(string text, int end)
    {
        var rest = text[end..].TrimStart(' ', '\t', '\r', '\n');
        return rest.Length == 0 || rest[0] is '.' or '!' or '?' or '…';
    }

    private static bool JoinedForm(string word) =>
        JoinedHeads.Any(h => word.StartsWith(h, StringComparison.Ordinal) && JoinedTails.Contains(word[h.Length..]));
    private static readonly System.Text.RegularExpressions.Regex TanaTail = new("^[td][ao]n[ao]$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex CortanaShape = new("^c[a-z]{1,3}[td][ao]n[ao]$");

    private static WakeMatch Build(string text, string name, int end) =>
        new(name, text[end..].TrimStart(' ', '\t', ',', ':', ';', '.', '-', '!', '?', '…', '—', '–').Trim(), end);

    private static string? Classify(string joined, int tokens)
    {
        var word = joined.ToLowerInvariant();
        if (word.EndsWith("'s") || word.EndsWith("’s")) word = word[..^2];
        word = word.Replace("'", "").Replace("’", "");
        if (word is "mydot" or "mydots") return "myDot";
        // Whisper writes the spoken name correctly as "Court Anna" (also joined or with one n), and often as "Of course, Anna".
        if (word is "courtanna" or "courtana" or "ofcourseanna" or "ofcourseana" or "cortanna" or "cornanna" or "cornana" or "quartana") return "Cortana";
        if (word.StartsWith("ofcourse")) return null;
        if (JoinedForm(word)) return "Cortana";
        if (word.Length < 5 || word.Length > 9) return null;
        if (tokens == 2 && word.StartsWith("my")) return null;
        var canonical = word;
        if (canonical[0] is 'k' or 'q') canonical = "c" + canonical[1..];
        canonical = canonical.Replace("ou", "o");
        if (Distance(canonical, "cortana") <= 1) return "Cortana";
        // Looser: c/k/q start, ends in -tana/-dona etc., within 2 edits ("quartana", "cuartana").
        var loose = canonical.Replace("ua", "a");
        return CortanaShape.IsMatch(loose) && Distance(loose, "cortana") <= 2 ? "Cortana" : null;
    }

    private static List<(string Word, int End)> Tokenize(string text)
    {
        var list = new List<(string, int)>();
        var i = 0;
        while (i < text.Length && list.Count < 4)
        {
            while (i < text.Length && !char.IsLetterOrDigit(text[i])) i++;
            if (i >= text.Length) break;
            var start = i;
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || ((text[i] == '\'' || text[i] == '’') && i + 1 < text.Length && char.IsLetter(text[i + 1])))) i++;
            list.Add((text[start..i], i));
        }
        return list;
    }

    internal static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var current = new int[b.Length + 1];
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            previous = current;
        }
        return previous[b.Length];
    }
}

/// <summary>What a live segment means for the wake tracker: nothing, a request, or "armed" (wake name heard, request expected next).</summary>
internal enum WakeKind { None, Request, Armed }
/// <summary>Outcome of <see cref="WakeTracker.Process"/>: the kind and, for a request, its text.</summary>
internal sealed record WakeDecision(WakeKind Kind, string Request = "");
/// <summary>Outcome of <see cref="WakeTracker.ProcessSegment"/>: all requests in the segment, whether the tracker is now armed, and a match reason.</summary>
internal sealed record WakeSegmentResult(List<WakeHit> Requests, bool Armed, string Reason);

// Live-segment wake state. Only live transcription results are ever given to Process; logs are never replayed through it.
/// <summary>Tracks wake state across live segments: armed state, de-duplication of repeats, and the follow-up conversation window. Thread-safe except where noted.</summary>
internal sealed class WakeTracker
{
    /// <summary>How long after being armed the next segment counts as the request.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(8);
    /// <summary>Identical or contained repeat requests within this span are dropped.</summary>
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(10);
    private DateTimeOffset? armedAt;
    private readonly List<(string[] Words, DateTimeOffset At)> recent = new();

    /// <summary>True while armed (not synchronized).</summary>
    public bool Armed => armedAt != null;

    private readonly object gate = new();
    private bool awaitingReply;
    private DateTimeOffset? followUpUntil;
    private TimeSpan followUpLength;

    // After a wake request is delivered the tracker waits for the reply to finish; ReplyFinished then opens the window.
    /// <summary>Opens the follow-up window for <paramref name="length"/> from <paramref name="now"/>, but only if a request was delivered and its reply was awaited.</summary>
    public void ReplyFinished(DateTimeOffset now, TimeSpan length)
    {
        lock (gate)
        {
            if (!awaitingReply || length <= TimeSpan.Zero) return;
            awaitingReply = false;
            followUpLength = length;
            followUpUntil = now + length;
        }
    }

    // The app's own speech keeps the window from expiring while it talks.
    public void ExtendFollowUp(DateTimeOffset until)
    {
        lock (gate) { if (followUpUntil != null && until + followUpLength > followUpUntil) followUpUntil = until + followUpLength; }
    }

    /// <summary>True if the follow-up window is open at <paramref name="now"/>.</summary>
    public bool FollowUpActive(DateTimeOffset now) { lock (gate) return followUpUntil is { } until && now <= until; }

    // Privacy, lock, pause, meeting and the setting going to 0 all end the conversation window.
    public void CancelFollowUp() { lock (gate) { awaitingReply = false; followUpUntil = null; } }

    /// <summary>Single-request convenience over <see cref="ProcessSegment"/>: returns the first request, or Armed/None.</summary>
    public WakeDecision Process(string text, DateTimeOffset now)
    {
        var result = ProcessSegment(text, now);
        if (result.Requests.Count > 0) return new WakeDecision(WakeKind.Request, result.Requests[0].Request);
        return new WakeDecision(result.Armed ? WakeKind.Armed : WakeKind.None);
    }

    /// <summary>Evaluates one live transcribed segment. Any request found starts waiting for the reply to finish and closes the current follow-up window.</summary>
    public WakeSegmentResult ProcessSegment(string text, DateTimeOffset now)
    {
        lock (gate)
        {
            var result = ProcessCore(text, now);
            if (result.Requests.Count > 0) { awaitingReply = true; followUpUntil = null; }
            return result;
        }
    }

    // All wake requests in one live segment, with identical or contained repeats inside 10 s collapsed to one.
    private WakeSegmentResult ProcessCore(string text, DateTimeOffset now)
    {
        var hits = WakeWord.MatchAll(text);
        var requests = new List<WakeHit>();
        var inWindow = followUpUntil is { } until && now <= until;
        if (followUpUntil != null && !inWindow) followUpUntil = null;
        if (armedAt is { } at)
        {
            armedAt = null;
            if (now - at <= Window)
            {
                var follow = hits.Count > 0 && hits[0].Reason.StartsWith("segment-start") ? hits[0].Request : text.Trim();
                if (follow.Length > 0)
                {
                    if (!IsRepeat(follow, now)) requests.Add(new WakeHit("Cortana", follow, "armed-follow-up"));
                    return new WakeSegmentResult(requests, false, "armed-follow-up");
                }
                armedAt = now;
                return new WakeSegmentResult(requests, true, "armed");
            }
        }
        foreach (var hit in hits)
            if (hit.Request.Length > 0 && !IsRepeat(hit.Request, now)) requests.Add(hit);
        var armed = hits.Count > 0 && hits[^1].Request.Length == 0;
        if (armed) armedAt = now;
        // Conversation window: speech without the wake name is a follow-up.
        if (inWindow && requests.Count == 0 && !armed && hits.Count == 0)
        {
            var plain = text.Trim();
            if (plain.Any(char.IsLetterOrDigit) && !IsRepeat(plain, now))
            {
                requests.Add(new WakeHit("Cortana", plain, "follow-up-window"));
                return new WakeSegmentResult(requests, false, "follow-up-window");
            }
        }
        return new WakeSegmentResult(requests, armed, hits.Count > 0 ? hits[0].Reason : "");
    }

    private bool IsRepeat(string request, DateTimeOffset now)
    {
        recent.RemoveAll(r => now - r.At > DedupeWindow);
        var words = Normalize(request);
        foreach (var (other, _) in recent)
            if (Contains(other, words) || Contains(words, other)) return true;
        recent.Add((words, now));
        return false;
    }

    private static string[] Normalize(string text) =>
        text.ToLowerInvariant().Split(new[] { ' ', '\t', '\r', '\n', ',', '.', '!', '?', ';', ':', '…' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Replace("'", "").Replace("’", "")).Where(w => w.Length > 0).ToArray();

    // Equal, or the shorter request (3+ words) is entirely contained in the longer ("what time is it" in "can you tell me what time it is").
    private static bool Contains(string[] longer, string[] shorter)
    {
        if (shorter.Length == 0) return longer.Length == 0;
        if (longer.Length != shorter.Length && shorter.Length < 3) return false;
        var set = longer.ToHashSet();
        return shorter.All(set.Contains);
    }

    // The keyword/VAD vote heard the wake word that the text matcher missed: the next segment inside the window is the request.
    /// <summary>Arms the tracker (if not already armed) so the next segment inside <see cref="Window"/> is treated as the request.</summary>
    public void ArmFromVote(DateTimeOffset now) { lock (gate) { if (armedAt == null) armedAt = now; } }

    /// <summary>Clears the armed state and the repeat history; the follow-up window is not affected.</summary>
    public void Reset() { lock (gate) { armedAt = null; recent.Clear(); } }
}
