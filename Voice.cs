// Text-to-speech core: voice settings, reply-text cleanup, voice selection, Piper/Kokoro catalogs, the speaking engine and its queue controller.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace MyDot;

/// <summary>A selectable voice; <c>Id</c> is prefixed by its engine (piper:, kokoro:, edge:, chatterbox:) or is a Windows voice id.</summary>
internal sealed record VoiceChoice(string Id, string Name, string Language, bool Male);

/// <summary>Scales synthesis timeouts so slow machines finish a chunk instead of falling back.</summary>
internal static class VoiceTimeouts
{
    /// <summary>When true (default), timeouts are tripled; mirrors the FavorCompleteness setting.</summary>
    public static volatile bool Favor = true;
    /// <summary>Converts a base timeout in seconds to a TimeSpan, tripled while <see cref="Favor"/> is set.</summary>
    public static TimeSpan Of(double seconds) => TimeSpan.FromSeconds(seconds * (Favor ? 3 : 1));
}

// Per-chunk counts only (never the spoken text): words in, audio seconds out, words the lexicon had to derive or could not speak.
/// <summary>Appends per-chunk diagnostics to data\voice-trace.jsonl when <see cref="Root"/> is set; the file is trimmed to the last 500 lines past about 300 KB.</summary>
internal static class VoiceTrace
{
    /// <summary>App root folder; tracing is off while null.</summary>
    public static string? Root;
    private static readonly object Gate = new();

    // Normal speech runs about 2-4 words per second; far fewer suggests dropped words.
    internal static bool Suspicious(int words, double seconds) => words >= 4 && seconds > 0 && words / seconds > 6.5;

    /// <summary>Records one synthesized chunk (counts only, never text); failures are swallowed.</summary>
    /// <param name="derived">Words whose pronunciation was derived rather than found in the lexicon.</param>
    /// <param name="unresolved">Words that could not be pronounced.</param>
    public static void Chunk(string engine, int words, double audioSeconds, int derived, int unresolved)
    {
        var root = Root; if (root == null) return;
        try
        {
            var path = Path.Combine(root, "data", "voice-trace.jsonl");
            var line = JsonSerializer.Serialize(new { at = DateTime.UtcNow, engine, words, audioSeconds = Math.Round(audioSeconds, 2), derived, unresolved, suspicious = Suspicious(words, audioSeconds) || unresolved > 0 });
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, line + Environment.NewLine);
                var info = new FileInfo(path);
                if (info.Length > 300_000) File.WriteAllLines(path, File.ReadLines(path).TakeLast(500));
            }
        }
        catch (Exception) { /* diagnostics only */ }
    }
}

/// <summary>User-adjustable spoken-reply settings, persisted to data\voice-settings.json.</summary>
internal sealed class VoiceSettings
{
    /// <summary>Whether replies are spoken aloud.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Id of the chosen voice, or null to pick the best available automatically.</summary>
    public string? VoiceId { get; set; }
    /// <summary>Speaking speed multiplier (1.0 is normal); loaded values are clamped to 0.5-1.8.</summary>
    public double Speed { get; set; } = 0.95;
    /// <summary>Playback volume from 0 to 1; loaded values are clamped to that range.</summary>
    public double Volume { get; set; } = 0.9;
    // Global "stop speaking" hotkey (Win32 modifiers: Alt=1, Ctrl=2, Shift=4). Default Ctrl+Alt+S.
    /// <summary>Win32 modifier mask (Alt=1, Ctrl=2, Shift=4) of the global stop-speaking hotkey.</summary>
    public uint StopModifiers { get; set; } = 3;
    /// <summary>Virtual key of the stop-speaking hotkey.</summary>
    public uint StopKey { get; set; } = (uint)Keys.S;
    /// <summary>Display text of the stop-speaking hotkey.</summary>
    public string StopShortcut { get; set; } = "Ctrl+Alt+S";
    // Online (Microsoft Edge) voices send the reply text to Microsoft; off unless the user turns it on.
    /// <summary>Allows Edge online voices, which send reply text to Microsoft; off by default.</summary>
    public bool AllowOnline { get; set; }
    // Speak the greeting once at each real app start (default ON); allowed even when spoken replies are off.
    /// <summary>Whether the greeting is spoken at app start, even when spoken replies are off.</summary>
    public bool GreetAtStartup { get; set; } = true;
    // Favor completeness over latency: synthesis timeouts are tripled so a slow machine finishes a chunk instead of falling back.
    /// <summary>Triples synthesis timeouts so slow machines finish a chunk instead of falling back (see <see cref="VoiceTimeouts"/>).</summary>
    public bool FavorCompleteness { get; set; } = true;
    // Files written before version 2 may pin a robotic Windows voice chosen by default; they re-pick the best voice once.
    /// <summary>Settings schema version; files older than <see cref="CurrentVersion"/> have their saved voice reset on load.</summary>
    public int Version { get; set; }
    /// <summary>The settings version written by this build.</summary>
    public const int CurrentVersion = 3;

    /// <summary>Returns a shallow copy.</summary>
    public VoiceSettings Copy() => (VoiceSettings)MemberwiseClone();

    private static string PathFor(string root) => Path.Combine(root, "data", "voice-settings.json");

    /// <summary>Loads and sanitizes the saved settings; returns defaults if the file is missing or unreadable.</summary>
    public static VoiceSettings Load(string root)
    {
        try
        {
            if (!File.Exists(PathFor(root))) return new();
            var loaded = JsonSerializer.Deserialize<VoiceSettings>(File.ReadAllText(PathFor(root))) ?? new();
            loaded.Speed = Math.Clamp(double.IsFinite(loaded.Speed) ? loaded.Speed : 0.95, 0.5, 1.8);
            loaded.Volume = Math.Clamp(double.IsFinite(loaded.Volume) ? loaded.Volume : 0.9, 0, 1);
            if (loaded.Version < CurrentVersion) { loaded.VoiceId = null; loaded.Version = CurrentVersion; }
            if (loaded.StopKey == 0 || (loaded.StopModifiers & 3) == 0 || string.IsNullOrWhiteSpace(loaded.StopShortcut))
            { loaded.StopModifiers = 3; loaded.StopKey = (uint)Keys.S; loaded.StopShortcut = "Ctrl+Alt+S"; }
            return loaded;
        }
        catch { return new(); }
    }

    /// <summary>Writes the settings (stamped with the current version) to the data folder.</summary>
    public void Save(string root)
    {
        Version = CurrentVersion;
        Directory.CreateDirectory(Path.GetDirectoryName(PathFor(root))!);
        ConversationStore.Save(PathFor(root), this);
    }
}

/// <summary>The spoken startup greeting and the rule for when to repeat it.</summary>
internal static class VoiceGreeting
{
    /// <summary>Greeting text as shown on screen.</summary>
    public static string Text => $"Hi, I'm {Edition.Current.AssistantName}. Would you like me to take notes?";
    // Spoken form only: the voice says "Court Anna" so that the name is pronounced and later recognized as the wake name.
    /// <summary>Greeting text as spoken, using the pronounceable assistant name.</summary>
    public static string SpokenText => $"Hi, I'm {Edition.Current.SpokenName}. Would you like me to take notes?";
    /// <summary>Minimum time between spoken greetings.</summary>
    public static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(60);
    // A relaunch loop must not repeat the greeting; a real start or an update relaunch is always far apart.
    /// <summary>True when greeting at startup is enabled and the last greeting is absent or at least <see cref="MinimumGap"/> old.</summary>
    public static bool ShouldGreet(VoiceSettings settings, DateTimeOffset? lastGreeted, DateTimeOffset now) =>
        settings.GreetAtStartup && (lastGreeted is null || now - lastGreeted.Value >= MinimumGap);
}

// Turns a Markdown supervisor reply into a short, safe thing to say aloud.
/// <summary>Converts Markdown replies into plain speakable text (secrets, IDs, links, paths, code and tables are removed or summarized) and splits it into chunks.</summary>
internal static class VoiceText
{
    /// <summary>Target maximum characters of the first chunk (kept short so audio starts quickly).</summary>
    public const int FirstChunkChars = 180;
    /// <summary>Target maximum characters of later chunks.</summary>
    public const int LaterChunkChars = 600;

    private static readonly Regex Guid = new(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.Compiled);
    private static readonly Regex HexId = new(@"\b(?=[0-9a-f]*\d)(?=[0-9a-f]*[a-f])[0-9a-f]{7,40}\b", RegexOptions.Compiled);
    private static readonly Regex Version = new(@"(?<!\bversion\s)\bv?(\d+(?:\.\d+){2,3})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex[] Secrets =
    {
        new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|$)", RegexOptions.Compiled),
        new(@"\b(sk|pk|rk)-[A-Za-z0-9_\-]{16,}", RegexOptions.Compiled),
        new(@"\bgh[pousr]_[A-Za-z0-9]{20,}", RegexOptions.Compiled),
        new(@"\bgithub_pat_[A-Za-z0-9_]{20,}", RegexOptions.Compiled),
        new(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled),
        new(@"\beyJ[\w\-]{8,}\.[\w\-]{8,}\.[\w\-]*", RegexOptions.Compiled),
        new(@"\bBearer\s+[A-Za-z0-9._~+/=\-]{8,}", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"\b(password|passwd|pwd|secret|token|api[_\-]?key|client[_\-]?secret|connection[_\-]?string|accountkey|sas)\b\s*[:=]\s*\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase),
        new(@"(?<![\w/\\.])(?=[A-Za-z0-9+/=_\-]*\d)(?=[A-Za-z0-9+/=_\-]*[A-Za-z])[A-Za-z0-9+/=_\-]{32,}(?![\w/\\])", RegexOptions.Compiled),
    };
    private static readonly Regex Fence = new(@"```[\s\S]*?(```|$)", RegexOptions.Compiled);
    private static readonly Regex Label = new(@"^\s*(\*\*|__)?\s*(COPILOT|myDot)\s*:\s*(\*\*|__)?\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Image = new(@"!\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex Url = new(@"(?:https?://|ftp://|www\.)[^\s<>)\]]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WinPath = new(@"(?:[A-Za-z]:[\\/]|\\\\)[^\s""'<>|*?`]*", RegexOptions.Compiled);
    private static readonly Regex UnixPath = new(@"(?<![\w:./\\])(?:~|\.{1,2})?/(?:[\w.\-@]+/)*[\w.\-@]+", RegexOptions.Compiled);
    private static readonly Regex Tag = new(@"</?[A-Za-z][^>]*>", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^\s*(?:[-*+]|\d+[.)])\s+", RegexOptions.Compiled);
    private static readonly Regex InlineList = new(@"(?:^|\s)1[.)]\s+[A-Z][^\n]*?[.!?;,]\s+2[.)]\s+[A-Z]", RegexOptions.Compiled);
    private static readonly Regex InlineBreak = new(@"(?<![\n\d])\s+(?=\d{1,2}[.)]\s+[A-Z])", RegexOptions.Compiled);
    private static readonly Regex Rule = new(@"^\s*([-*_=]\s*){3,}$", RegexOptions.Compiled);
    private static readonly Regex Emphasis = new(@"\*+|(?<!\w)_+|_+(?!\w)|~~", RegexOptions.Compiled);

    // Returns the COMPLETE reply as plain speakable prose, one paragraph or list item per line. Only code blocks and tables
    // cannot be spoken; when present, one short sentence says so.
    /// <summary>Returns the whole reply as plain prose, one paragraph or list item per line, with secrets replaced by "a secret value"; code and tables are replaced by a note that they are on screen.</summary>
    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        bool code = false, table = false;
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = Regex.Replace(text, @"(?m)^[ \t]*(>[ \t]?)+", "");
        text = Label.Replace(text, "");
        text = Guid.Replace(text, "an ID");
        text = HexId.Replace(text, "an ID");
        foreach (var secret in Secrets)
            text = secret.Replace(text, "a secret value");
        if (Fence.IsMatch(text)) { code = true; text = Fence.Replace(text, "\n"); }
        // A numbered list written inline ("1. A. 2. B. 3. C.") becomes one line per item so each is read as First, Second, Third.
        if (InlineList.IsMatch(text)) text = InlineBreak.Replace(text, "\n");

        var paragraphs = new List<string>();
        var current = new List<string>();
        void Flush() { if (current.Count > 0) paragraphs.Add(Sentence(string.Join(" ", current))); current.Clear(); }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw;
            if (string.IsNullOrWhiteSpace(line) || Rule.IsMatch(line)) { Flush(); continue; }
            if (line.TrimStart().StartsWith('|') || (line.Contains('|') && Regex.IsMatch(line, @"^\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$")))
            { table = true; Flush(); continue; }
            line = Regex.Replace(line, @"^\s*#{1,6}\s+", "");
            var isItem = Bullet.IsMatch(line);
            var number = Regex.Match(line, @"^\s*(\d{1,3})[.)]\s+");
            if (isItem) line = Bullet.Replace(line, "");
            line = SpeakableInline(line).Trim();
            if (line.Length == 0) continue;
            if (isItem)
            {
                Flush();
                var spoken = Sentence(line);
                if (number.Success) spoken = Ordinal(int.Parse(number.Groups[1].Value)) + ", " + char.ToLowerInvariant(spoken[0]) + spoken[1..];
                paragraphs.Add(spoken);
                continue;
            }
            current.Add(line);
        }
        Flush();

        var result = string.Join("\n", paragraphs).Trim();
        if (!result.Any(char.IsLetterOrDigit)) result = "";
        if (code || table)
            result = (result + "\n" + (code && table ? "The code and the table are on screen." : code ? "The code is on screen." : "The table is on screen.")).Trim();
        return result;
    }

    private static readonly string[] Ordinals = { "", "First", "Second", "Third", "Fourth", "Fifth", "Sixth", "Seventh", "Eighth", "Ninth", "Tenth" };
    private static string Ordinal(int n) => n >= 1 && n < Ordinals.Length ? Ordinals[n] : $"Item {n}";

    // Splits cleaned text at sentence boundaries: a short first chunk so audio starts quickly, larger ones after.
    /// <summary>Splits cleaned text into chunks at sentence boundaries (very long sentences at commas or spaces), using <paramref name="first"/> then <paramref name="later"/> as character limits.</summary>
    public static List<string> Chunks(string text, int first = FirstChunkChars, int later = LaterChunkChars)
    {
        var chunks = new List<string>();
        var current = new StringBuilder();
        foreach (var sentence in Sentences(text))
        {
            var limit = chunks.Count == 0 ? first : later;
            if (current.Length > 0 && current.Length + 1 + sentence.Length > limit) { chunks.Add(current.ToString()); current.Clear(); limit = later; }
            foreach (var piece in sentence.Length > limit ? Wrap(sentence, limit) : new List<string> { sentence })
            {
                if (current.Length > 0 && current.Length + 1 + piece.Length > limit) { chunks.Add(current.ToString()); current.Clear(); }
                if (current.Length > 0) current.Append(' ');
                current.Append(piece);
            }
        }
        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks;
    }

    private static IEnumerable<string> Sentences(string text) =>
        text.Split('\n').SelectMany(line => Regex.Split(line.Trim(), @"(?<=[.!?])\s+(?=[A-Z""'(\d])")).Select(s => s.Trim()).Where(s => s.Length > 0);

    // A single very long sentence is split at commas, then spaces.
    private static List<string> Wrap(string sentence, int max)
    {
        var pieces = new List<string>();
        var rest = sentence;
        while (rest.Length > max)
        {
            var head = rest[..max];
            var cut = head.LastIndexOfAny(new[] { ',', ';', ':' });
            if (cut < max / 3) cut = head.LastIndexOf(' ');
            if (cut <= 0) cut = max - 1;
            pieces.Add(rest[..(cut + 1)].Trim());
            rest = rest[(cut + 1)..].Trim();
        }
        if (rest.Length > 0) pieces.Add(rest);
        return pieces;
    }

    private static string SpeakableInline(string line)
    {
        line = Image.Replace(line, "$1");
        line = Link.Replace(line, "$1");
        line = Url.Replace(line, "a link");
        line = WinPath.Replace(line, m => PathPhrase(m.Value));
        line = UnixPath.Replace(line, m => PathPhrase(m.Value));
        line = Tag.Replace(line, "");
        line = line.Replace("`", "");
        // Quote marks are not read aloud, and a quote glued to a word can make an engine drop the quoted word.
        line = Regex.Replace(line, @"[""“”„«»]", "");
        line = Regex.Replace(line, @"(?<!\w)['‘’]|['‘’](?!\w)", "");
        line = Emphasis.Replace(line, "");
        line = Version.Replace(line, "version $1");
        line = Regex.Replace(line, @"(?<=\d)\s?%", " percent");
        return Regex.Replace(line, @"\s+", " ");
    }

    private static string PathPhrase(string path)
    {
        var trimmed = path.TrimEnd('.', ',', ';', ':', ')', '\\', '/');
        var name = trimmed.Split('\\', '/').LastOrDefault() ?? "";
        return name.Length > 0 && name.Contains('.') && !name.StartsWith('.') ? $"the file {name.Replace(".", " dot ")}" : "a file path";
    }

    private static string Sentence(string value)
    {
        value = value.Trim();
        return value.Length == 0 || ".!?:;".Contains(value[^1]) ? value : value + ".";
    }
}

// Stop-speaking input rules (pure, self-tested).
/// <summary>Pure rules for the stop-speaking keys.</summary>
internal static class StopSpeaking
{
    /// <summary>True for an unmodified Escape key press.</summary>
    public static bool IsStopKey(Keys key, bool control, bool alt, bool shift) => key == Keys.Escape && !control && !alt && !shift;

    /// <summary>Formats a modifier mask and key as text such as "Ctrl+Alt+S".</summary>
    public static string Describe(uint modifiers, Keys key) =>
        string.Join("+", new[] { (modifiers & 2) != 0 ? "Ctrl" : null, (modifiers & 1) != 0 ? "Alt" : null, (modifiers & 4) != 0 ? "Shift" : null, key.ToString() }.Where(p => p != null));

    // Needs Ctrl or Alt so ordinary typing can never stop speech, and must not be a bare modifier key.
    /// <summary>True when the hotkey includes Ctrl or Alt and is not just a modifier or Windows key.</summary>
    public static bool IsValidShortcut(uint modifiers, Keys key) =>
        (modifiers & 3) != 0 && key is not (Keys.None or Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin);
}

/// <summary>Chooses the default voice from the available list.</summary>
internal static class VoicePicker
{
    // Natural/neural voices first, then a calm male English voice (David is deeper than Mark).
    /// <summary>Returns the saved voice if still available, otherwise the highest-scoring one; null when the list is empty.</summary>
    public static VoiceChoice? Choose(IReadOnlyList<VoiceChoice> voices, string? savedId)
    {
        if (voices.Count == 0) return null;
        if (savedId != null && voices.FirstOrDefault(v => v.Id == savedId) is { } saved) return saved;
        return voices.OrderByDescending(Score).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase).First();
    }

    /// <summary>Ranks a voice for automatic selection (higher is better); online voices score -1000 so they are never chosen automatically.</summary>
    internal static int Score(VoiceChoice v)
    {
        // Online voices are never an automatic or gender-based choice; the user must pick one by name.
        if (EdgeCatalog.IsOnline(v.Id)) return -1000;
        var score = 0;
        if (v.Id.StartsWith(ExpressiveCatalog.Prefix, StringComparison.Ordinal)) score += 1800;
        else if (v.Id.StartsWith(KokoroCatalog.Prefix, StringComparison.Ordinal)) score += 4000 + (v.Id == KokoroCatalog.DefaultId ? 500 : 0);
        else if (v.Id.StartsWith(PiperCatalog.Prefix, StringComparison.Ordinal)) score += 2000;
        if (Regex.IsMatch(v.Name, "natural|neural|online", RegexOptions.IgnoreCase)) score += 1000;
        if (v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) score += 300;
        if (v.Language.Equals("en-US", StringComparison.OrdinalIgnoreCase) || v.Language.Equals("en-GB", StringComparison.OrdinalIgnoreCase)) score += 20;
        if (v.Male) score += 100;
        if (v.Name.Contains("Guy", StringComparison.OrdinalIgnoreCase) || v.Name.Contains("Ryan", StringComparison.OrdinalIgnoreCase)) score += 30;
        if (v.Name.Contains("David", StringComparison.OrdinalIgnoreCase)) score += 15;
        else if (v.Name.Contains("Mark", StringComparison.OrdinalIgnoreCase)) score += 10;
        if (v.Name.Contains("Desktop", StringComparison.OrdinalIgnoreCase)) score -= 5;
        return score;
    }
}

/// <summary>A Piper voice: <c>ModelPath</c> is the .onnx file and <c>SampleRate</c> its audio rate in Hz.</summary>
internal sealed record PiperVoice(string Id, string Name, string Language, bool Male, string ModelPath, int SampleRate);

/// <summary>A requested voice change; null members mean "leave unchanged". The adjust values are "slower"/"faster" and "louder"/"quieter".</summary>
internal sealed record VoiceChange(string? Voice, string? Gender, double? Speed, string? SpeedAdjust, double? Volume, string? VolumeAdjust, bool? Enabled);

// Pure helpers behind the supervisor's list_voices / set_voice / speak_sample tools (self-tested).
/// <summary>Voice lookup and settings-change logic for the voice tools.</summary>
internal static class VoiceCommands
{
    private static readonly HashSet<string> Filler = new() { "the", "a", "voice", "use", "switch", "to", "please", "speak", "with", "in" };

    private static string Norm(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

    private static IEnumerable<string> Words(VoiceChoice v)
    {
        var words = Norm(v.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries).AsEnumerable();
        var colon = v.Id.IndexOf(':');
        if (colon > 0) words = words.Concat(Norm(v.Id[(colon + 1)..]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return words;
    }

    // Loose name match: every word the user said must appear in the voice's name or id; best-ranked voice wins.
    /// <summary>Finds a voice by exact id or by loose name match (all spoken words must appear in the name or id); the best-scoring match wins, null if none.</summary>
    public static VoiceChoice? Match(IReadOnlyList<VoiceChoice> voices, string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        if (voices.FirstOrDefault(v => v.Id.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        var wanted = Norm(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Filler.Contains(w)).ToArray();
        if (wanted.Length == 0) return null;
        var hits = voices.Where(v => { var words = Words(v).ToHashSet(); return wanted.All(words.Contains); }).ToList();
        if (hits.Count == 0) hits = voices.Where(v => { var all = string.Join(' ', Words(v)); return wanted.All(all.Contains); }).ToList();
        return hits.OrderByDescending(VoicePicker.Score).FirstOrDefault();
    }

    /// <summary>Best-scoring voice of the given gender ("male" or anything else for female), or null.</summary>
    public static VoiceChoice? BestOfGender(IReadOnlyList<VoiceChoice> voices, string gender) =>
        voices.Where(v => v.Male == gender.Equals("male", StringComparison.OrdinalIgnoreCase)).OrderByDescending(VoicePicker.Score).FirstOrDefault();

    /// <summary>Short spoken name of a voice, without descriptions or vendor/"Desktop" decorations.</summary>
    public static string FirstName(VoiceChoice v)
    {
        var name = v.Name.Split(" - ")[0].Split('(')[0].Trim();
        name = Regex.Replace(name, @"^Microsoft\s+|\s+(Desktop|Online|Mobile)\b.*$", "", RegexOptions.IgnoreCase).Trim();
        return name.Length == 0 ? v.Name : name;
    }

    /// <summary>Short sentence used to demonstrate a voice.</summary>
    public static string SampleText(VoiceChoice v) => $"Hello John, this is {FirstName(v)}. This is how I sound when I read your replies.";

    // Applies a requested change to a copy of the settings; throws ArgumentException (user-readable) for unknown voices.
    /// <summary>Applies the change to a copy of the settings (speed clamped 0.5-1.8, volume 0-1, relative steps 0.15 and 0.1) and lists what changed; throws ArgumentException for unknown voices.</summary>
    /// <param name="changes">Human-readable descriptions of each applied change.</param>
    public static VoiceSettings Apply(IReadOnlyList<VoiceChoice> voices, VoiceSettings current, VoiceChange change, out List<string> changes)
    {
        var next = current.Copy();
        changes = new List<string>();
        VoiceChoice? target = null;
        if (!string.IsNullOrWhiteSpace(change.Voice))
        {
            target = Match(voices, change.Voice) ?? throw new ArgumentException($"No installed voice matches \"{change.Voice}\". Installed: {string.Join(", ", voices.Select(FirstName))}.");
        }
        else if (!string.IsNullOrWhiteSpace(change.Gender))
        {
            target = BestOfGender(voices, change.Gender!) ?? throw new ArgumentException($"No installed {change.Gender} voice.");
        }
        if (target != null) { next.VoiceId = target.Id; changes.Add($"voice: {target.Name}"); }
        double? speed = change.Speed;
        if (speed == null && change.SpeedAdjust is "slower" or "faster") speed = current.Speed + (change.SpeedAdjust == "slower" ? -0.15 : 0.15);
        if (speed is { } s && double.IsFinite(s)) { next.Speed = Math.Round(Math.Clamp(s, 0.5, 1.8), 2); changes.Add($"speed: {next.Speed:0.##}"); }
        double? volume = change.Volume;
        if (volume == null && change.VolumeAdjust is "louder" or "quieter") volume = current.Volume + (change.VolumeAdjust == "quieter" ? -0.1 : 0.1);
        if (volume is { } v && double.IsFinite(v)) { next.Volume = Math.Round(Math.Clamp(v, 0, 1), 2); changes.Add($"volume: {next.Volume:0.##}"); }
        if (change.Enabled is { } enabled) { next.Enabled = enabled; changes.Add(enabled ? "spoken replies: on" : "spoken replies: off"); }
        return next;
    }
}

// Offline neural voices (Piper, MIT) kept under data\voices: engine\piper\piper.exe plus <name>.onnx and <name>.onnx.json.
/// <summary>Discovers installed offline Piper voices and builds Piper command lines.</summary>
internal static class PiperCatalog
{
    /// <summary>Voice id prefix identifying Piper voices.</summary>
    public const string Prefix = "piper:";
    private static readonly Dictionary<string, (string Name, bool Male)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en_US-ryan-high"] = ("Ryan - US male, calm (neural, high quality)", true),
        ["en_US-john-medium"] = ("John - US male (neural)", true),
        ["en_US-norman-medium"] = ("Norman - US male (neural)", true),
        ["en_US-lessac-high"] = ("Lessac - US female (neural, high quality)", false),
        ["en_GB-cori-high"] = ("Cori - British female (neural, high quality)", false),
        ["en_US-kristin-medium"] = ("Kristin - US female (neural)", false),
    };

    /// <summary>Folder under the app root that holds offline voice engines and models.</summary>
    public static string VoicesDir(string root) => Path.Combine(root, "data", "voices");
    /// <summary>Path of piper.exe.</summary>
    public static string ExePath(string root) => Path.Combine(VoicesDir(root), "engine", "piper", "piper.exe");

    /// <summary>Lists voices that have both a .onnx model and a valid .onnx.json config; empty if Piper is not installed.</summary>
    public static IReadOnlyList<PiperVoice> Discover(string root)
    {
        var dir = VoicesDir(root);
        if (!File.Exists(ExePath(root)) || !Directory.Exists(dir)) return Array.Empty<PiperVoice>();
        var found = new List<PiperVoice>();
        foreach (var model in Directory.EnumerateFiles(dir, "*.onnx"))
        {
            var stem = Path.GetFileNameWithoutExtension(model);
            var config = model + ".json";
            if (!File.Exists(config)) continue;
            try
            {
                using var json = JsonDocument.Parse(File.ReadAllText(config));
                var rate = json.RootElement.GetProperty("audio").GetProperty("sample_rate").GetInt32();
                if (rate < 8000 || rate > 48000) continue;
                var language = stem.Split('-')[0].Replace('_', '-');
                var (name, male) = Known.TryGetValue(stem, out var k) ? k : ($"{stem} (neural)", false);
                found.Add(new PiperVoice(Prefix + stem, name, language, male, model, rate));
            }
            catch (Exception) { /* unreadable voice is skipped; the Windows voices remain as fallback */ }
        }
        return found.OrderBy(v => v.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Builds Piper arguments (length scale is 1/speed, speed clamped 0.5-2.0); writes raw audio to stdout when <paramref name="outputFile"/> is null.</summary>
    public static IReadOnlyList<string> Arguments(PiperVoice voice, double speed, string? outputFile)
    {
        var args = new List<string>
        {
            "--model", voice.ModelPath,
            "--length_scale", (1.0 / Math.Clamp(speed, 0.5, 2.0)).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            "--sentence_silence", "0.25",
        };
        if (outputFile == null) args.Add("--output_raw");
        else { args.Add("--output_file"); args.Add(outputFile); }
        return args;
    }
}

/// <summary>A Kokoro voice; <c>Sid</c> is the model's speaker id and <c>British</c> selects the British lexicon.</summary>
internal sealed record KokoroVoice(string Id, string Name, string Language, bool Male, int Sid, bool British);

// Kokoro-82M (Apache-2.0) run through the sherpa-onnx offline TTS command line, all under data\voices.
/// <summary>Discovers the installed Kokoro model and builds sherpa-onnx command lines.</summary>
internal static class KokoroCatalog
{
    /// <summary>Voice id prefix identifying Kokoro voices.</summary>
    public const string Prefix = "kokoro:";
    /// <summary>Id of the preferred default Kokoro voice.</summary>
    public const string DefaultId = "kokoro:af_heart";

    // Speaker ids are fixed by the kokoro-multi-lang-v1_0 model (id2speaker metadata).
    private static readonly KokoroVoice[] Known =
    {
        new(Prefix + "af_heart", "Heart - US female, warm and neutral (Kokoro, default)", "en-US", false, 3, false),
        new(Prefix + "af_sarah", "Sarah - US female, calm (Kokoro)", "en-US", false, 9, false),
        new(Prefix + "bf_emma", "Emma - British female (Kokoro)", "en-GB", false, 21, true),
        new(Prefix + "bf_isabella", "Isabella - British female (Kokoro)", "en-GB", false, 22, true),
        new(Prefix + "am_michael", "Michael - US male (Kokoro)", "en-US", true, 16, false),
        new(Prefix + "am_adam", "Adam - US male (Kokoro)", "en-US", true, 11, false),
        new(Prefix + "bm_george", "George - British male (Kokoro)", "en-GB", true, 26, true),
    };

    /// <summary>Path of the sherpa-onnx offline TTS executable.</summary>
    public static string ExePath(string root) => Path.Combine(PiperCatalog.VoicesDir(root), "engine", "sherpa", "sherpa-onnx-offline-tts.exe");
    /// <summary>Folder holding the Kokoro model, voices, tokens and lexicons.</summary>
    public static string ModelDir(string root) => Path.Combine(PiperCatalog.VoicesDir(root), "kokoro");
    /// <summary>Path of the US or British pronunciation lexicon.</summary>
    public static string Lexicon(string root, bool british) => Path.Combine(ModelDir(root), british ? "lexicon-gb-en.txt" : "lexicon-us-en.txt");

    /// <summary>Returns the Kokoro voices only when the executable and all model files are present; otherwise empty.</summary>
    public static IReadOnlyList<KokoroVoice> Discover(string root)
    {
        var dir = ModelDir(root);
        var needed = new[] { "model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt", "lexicon-gb-en.txt" };
        if (!File.Exists(ExePath(root)) || needed.Any(f => !File.Exists(Path.Combine(dir, f)))) return Array.Empty<KokoroVoice>();
        return Known;
    }

    /// <summary>Builds sherpa-onnx arguments (length scale is 1/speed, speed clamped 0.5-2.0); <paramref name="extraLexicon"/> is appended to the lexicon list.</summary>
    public static IReadOnlyList<string> Arguments(string root, KokoroVoice voice, double speed, string wavPath, string text, string? extraLexicon)
    {
        var dir = ModelDir(root);
        var lexicon = Lexicon(root, voice.British);
        if (extraLexicon != null) lexicon += "," + extraLexicon;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return new List<string>
        {
            $"--kokoro-model={Path.Combine(dir, "model.onnx")}",
            $"--kokoro-voices={Path.Combine(dir, "voices.bin")}",
            $"--kokoro-tokens={Path.Combine(dir, "tokens.txt")}",
            $"--kokoro-lexicon={lexicon}",
            $"--kokoro-length-scale={(1.0 / Math.Clamp(speed, 0.5, 2.0)).ToString("0.###", inv)}",
            $"--num-threads={Math.Clamp(Environment.ProcessorCount / 2, 2, 8)}",
            $"--sid={voice.Sid}",
            $"--output-filename={wavPath}",
            text.TrimStart('-', ' '),
        };
    }
}

// Makes text safe for the Kokoro lexicon: the engine silently drops digits and unknown words, so those are spelled out.
/// <summary>Kokoro-ready text plus an optional temporary extra lexicon file; dispose to delete that file.</summary>
internal sealed class KokoroText : IDisposable
{
    /// <summary>The normalized text to synthesize.</summary>
    public string Text { get; }
    /// <summary>Temporary file of derived pronunciations, or null if none were needed.</summary>
    public string? LexiconFile { get; }
    // Words the lexicon lacked: how many got a derived pronunciation, and which (if any) could not be spoken at all.
    /// <summary>Number of words that received a derived pronunciation.</summary>
    public int DerivedWords { get; private init; }
    /// <summary>Words that could not be pronounced at all (the engine will drop them).</summary>
    public IReadOnlyList<string> Unresolved { get; private init; } = Array.Empty<string>();
    private KokoroText(string text, string? file) { Text = text; LexiconFile = file; }
    public void Dispose() { if (LexiconFile != null) try { File.Delete(LexiconFile); } catch (IOException) { /* temp file */ } }

    private static readonly Dictionary<string, Dictionary<string, string>> Cache = new();
    private static readonly string[] Ones = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
    private static readonly string[] Tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };
    private static readonly string[] Scales = { "", " thousand", " million", " billion" };

    /// <summary>Normalizes text for the voice's lexicon, writing any derived pronunciations to a temp file that <see cref="Dispose"/> removes.</summary>
    public static KokoroText Prepare(string root, KokoroVoice voice, string text)
    {
        var lexicon = LoadLexicon(KokoroCatalog.Lexicon(root, voice.British));
        var extra = new Dictionary<string, string>();
        var unresolved = new List<string>();
        var prepared = Normalize(text, lexicon, extra, unresolved);
        if (extra.Count == 0) return new KokoroText(prepared, null) { Unresolved = unresolved };
        var file = Path.Combine(Path.GetTempPath(), $"myDot-lex-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(file, extra.Select(kv => $"{kv.Key} {kv.Value}"));
        return new KokoroText(prepared, file) { DerivedWords = extra.Count, Unresolved = unresolved };
    }

    private static Dictionary<string, string> LoadLexicon(string path)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(path, out var cached)) return cached;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path))
            {
                var space = line.IndexOf(' ');
                if (space > 0) map.TryAdd(line[..space], line[(space + 1)..]);
            }
            return Cache[path] = map;
        }
    }

    // Pure and testable: lexicon is word -> phonemes; unknown inflections are added to extra using their base word.
    internal static string Normalize(string text, IReadOnlyDictionary<string, string> lexicon, IDictionary<string, string> extra, ICollection<string>? unresolved = null)
    {
        text = text.Replace('’', '\'').Replace('‘', '\'').Replace('“', '"').Replace('”', '"').Replace('—', ',').Replace('–', ' ');
        text = Regex.Replace(text, @"[""«»„]", " ");
        text = Regex.Replace(text, @"(?<!\w)'|'(?!\w)", " ");
        text = Regex.Replace(text, @"(?<=[a-z])(?=[A-Z])", " ");
        text = text.Replace("%", " percent").Replace("&", " and ");
        text = Regex.Replace(text, @"\d[\d,]*(?:\.\d+)*", m => " " + NumberWords(m.Value) + " ");
        text = Regex.Replace(text, @"[A-Za-z][A-Za-z']*", m =>
        {
            var word = m.Value.ToLowerInvariant();
            var acronym = Acronym(m.Value, lexicon);
            if (acronym != null) { extra[word] = acronym; return m.Value; }
            if (lexicon.ContainsKey(word) || extra.ContainsKey(word)) return m.Value;
            var inflected = Inflect(word, lexicon) ?? Derive(word, lexicon);
            if (inflected != null) extra[word] = inflected; else unresolved?.Add(word);
            return m.Value;
        });
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    // Kokoro drops any word missing from its lexicon, which silently removed acronyms such as "DNA". Short all-caps tokens that
    // the lexicon lacks are spelled letter by letter using the lexicon's own single-letter entries (d -> "d ˈ i"); a trailing
    // lowercase s ("APIs") adds the plural. Common pronounceable acronyms use the map.
    private static readonly Dictionary<string, string> AcronymWords = new(StringComparer.Ordinal)
    {
        ["GUI"] = "ɡ ˈ u i", ["JSON"] = "ʤ ˈ A s ə n", ["SQL"] = "s ˈ i k w ə l", ["YAML"] = "j ˈ æ m ə l",
    };

    private static string? Acronym(string token, IReadOnlyDictionary<string, string> lexicon)
    {
        var plural = token.Length > 2 && token[^1] == 's' && token[..^1].All(c => c is >= 'A' and <= 'Z');
        var core = plural ? token[..^1] : token;
        if (core.Length < 2 || core.Length > 6 || !core.All(c => c is >= 'A' and <= 'Z')) return null;
        if (!plural && lexicon.ContainsKey(core.ToLowerInvariant())) return null;
        if (plural && lexicon.ContainsKey(token.ToLowerInvariant())) return null;
        string spelled;
        if (AcronymWords.TryGetValue(core, out var known)) spelled = known;
        else
        {
            var parts = new List<string>();
            foreach (var c in core)
            {
                if (!lexicon.TryGetValue(char.ToLowerInvariant(c).ToString(), out var letter)) return null;
                parts.Add(letter);
            }
            spelled = string.Join(" ", parts);
        }
        return plural ? spelled + " z" : spelled;
    }

    private static string? Inflect(string word, IReadOnlyDictionary<string, string> lexicon)
    {
        foreach (var (suffix, add) in new[] { ("'s", "z"), ("s", "z"), ("es", "ɪ z") })
        {
            if (!word.EndsWith(suffix, StringComparison.Ordinal) || word.Length <= suffix.Length + 1) continue;
            if (!lexicon.TryGetValue(word[..^suffix.Length], out var phonemes)) continue;
            var last = phonemes.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            if (suffix == "es") return last is "s" or "z" or "ʃ" or "ʒ" or "ʧ" or "ʤ" ? phonemes + " " + add : null;
            if (last is "s" or "z" or "ʃ" or "ʒ" or "ʧ" or "ʤ") return phonemes + " ɪ z";
            return phonemes + " " + (last is "p" or "t" or "k" or "f" or "θ" ? "s" : "z");
        }
        return null;
    }

    private static readonly (string Suffix, string Phonemes)[] PlainSuffixes =
    {
        ("ness", "n ə s"), ("ment", "m ə n t"), ("less", "l ə s"), ("ful", "f ə l"), ("able", "ə b ə l"), ("est", "ɪ s t"), ("ish", "ɪ ʃ"),
    };
    private static readonly (string Prefix, string Phonemes)[] Prefixes =
    {
        ("under", "ˌ ʌ n d ɚ"), ("over", "ˌ O v ɚ"), ("non", "n ɑ n"), ("pre", "p ɹ i"), ("dis", "d ɪ s"), ("mis", "m ɪ s"), ("un", "ʌ n"), ("re", "ɹ i"),
    };

    // Kokoro drops any word its lexicon lacks, so inflections, prefixes, compounds and finally letter-by-letter spelling are
    // derived from known words ("quoted" was silently skipped this way). Returns null only when nothing can be built.
    internal static string? Derive(string word, IReadOnlyDictionary<string, string> lexicon)
    {
        string? Known(string w) => w.Length >= 2 && lexicon.TryGetValue(w, out var p) ? p : null;
        static string? Final(string p) => p.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        static string? Dup(string stem) => stem.Length > 2 && stem[^1] == stem[^2] ? stem[..^1] : null;
        string? Stem(string stem) => Regex.IsMatch(stem, @"[^aeiou][aeiou][^aeiouwxy]$")
            ? Known(stem + "e") ?? Known(stem) ?? (Dup(stem) is { } d1 ? Known(d1) : null)
            : Known(stem) ?? Known(stem + "e") ?? (Dup(stem) is { } d2 ? Known(d2) : null);

        if (word.EndsWith("ied") && word.Length > 4 && Known(word[..^3] + "y") is { } y) return y + " d";
        if (word.EndsWith("ed") && word.Length > 3 && Stem(word[..^2]) is { } ed)
            return ed + " " + (Final(ed) is "t" or "d" ? "ɪ d" : Final(ed) is "p" or "k" or "f" or "s" or "ʃ" or "ʧ" or "θ" ? "t" : "d");
        if (word.EndsWith("ing") && word.Length > 4 && Stem(word[..^3]) is { } ing) return ing + " ɪ ŋ";
        if (word.EndsWith("ily") && word.Length > 4 && Known(word[..^3] + "y") is { } ily) return ily + " l i";
        if (word.EndsWith("ly") && word.Length > 3 && Stem(word[..^2]) is { } ly) return ly + " l i";
        foreach (var (suffix, plural) in new[] { ("ers", " z"), ("er", "") })
            if (word.EndsWith(suffix) && word.Length > suffix.Length + 2 && Stem(word[..^suffix.Length]) is { } er) return er + " ə ɹ" + plural;
        foreach (var (suffix, add) in PlainSuffixes)
            if (word.EndsWith(suffix) && word.Length > suffix.Length + 2 && Stem(word[..^suffix.Length]) is { } s) return s + " " + add;
        foreach (var (prefix, add) in Prefixes)
            if (word.StartsWith(prefix) && word.Length > prefix.Length + 2 && Known(word[prefix.Length..]) is { } rest) return add + " " + rest;
        for (var i = 3; i <= word.Length - 3; i++)
            if (Known(word[..i]) is { } head && Known(word[i..]) is { } tail) return head + " " + tail;
        var letters = new List<string>();
        foreach (var c in word.Where(char.IsLetter))
        {
            if (!lexicon.TryGetValue(char.ToLowerInvariant(c).ToString(), out var letter)) return null;
            letters.Add(letter);
        }
        return letters.Count > 0 ? string.Join(" ", letters) : null;
    }

    internal static string NumberWords(string number)
    {
        var parts = number.Replace(",", "").Split('.');
        var words = new List<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0) continue;
            var digitwise = i > 0 && parts.Length == 2 || (part.Length > 1 && part[0] == '0') || part.Length > 12;
            words.Add(digitwise ? string.Join(" ", part.Select(c => Ones[c - '0'])) : Integer(long.Parse(part)));
        }
        return string.Join(" point ", words);
    }

    private static string Integer(long n)
    {
        if (n < 20) return Ones[n];
        var groups = new List<string>();
        for (var scale = 0; n > 0; scale++, n /= 1000)
        {
            var chunk = (int)(n % 1000);
            if (chunk == 0) continue;
            var h = chunk / 100; var rest = chunk % 100;
            var words = new List<string>();
            if (h > 0) words.Add(Ones[h] + " hundred");
            if (rest > 0) words.Add(rest < 20 ? Ones[rest] : Tens[rest / 10] + (rest % 10 > 0 ? " " + Ones[rest % 10] : ""));
            groups.Insert(0, string.Join(" ", words) + Scales[scale]);
        }
        return string.Join(" ", groups);
    }
}

// Local speech: Kokoro and Piper neural voices first, Windows OneCore voices (WinRT, offline) as fallback; played through NAudio.
/// <summary>Synthesizes and plays speech: Kokoro and Piper neural voices, optional Chatterbox/Edge voices, and Windows voices as fallback; audio is played through NAudio.</summary>
internal sealed class VoiceEngine : IDisposable
{
    private readonly string root;
    /// <summary>Creates an engine rooted at the app folder.</summary>
    public VoiceEngine(string root) { this.root = root; }

    /// <summary>Installed Piper voices.</summary>
    public IReadOnlyList<PiperVoice> PiperVoices() => PiperCatalog.Discover(root);
    /// <summary>Installed Kokoro voices.</summary>
    public IReadOnlyList<KokoroVoice> KokoroVoices() => KokoroCatalog.Discover(root);
    /// <summary>Edge online voices, if the helper is installed.</summary>
    public IReadOnlyList<EdgeVoice> EdgeVoices() => EdgeCatalog.Discover(root);
    /// <summary>Installed Chatterbox voices.</summary>
    public IReadOnlyList<ChatterboxVoice> ChatterboxVoices() => ExpressiveCatalog.Discover(root);
    private ExpressiveServer? expressive;
    private ExpressiveServer Expressive => expressive ??= new ExpressiveServer(root);
    /// <summary>Shuts down the Chatterbox server if it was started.</summary>
    public void Dispose() { expressive?.Dispose(); }
    /// <summary>Starts the Chatterbox server in the background so it is warm when needed; no-op if no Chatterbox voice is installed.</summary>
    public void PrewarmChatterbox() { if (ChatterboxVoices().Count > 0) Expressive.EnsureStarted(); }

    /// <summary>Every available voice: Kokoro, Piper, Chatterbox, Edge, then Windows voices.</summary>
    public IReadOnlyList<VoiceChoice> Voices()
    {
        var all = KokoroVoices().Select(v => new VoiceChoice(v.Id, v.Name, v.Language, v.Male)).ToList();
        all.AddRange(PiperVoices().Select(v => new VoiceChoice(v.Id, v.Name, v.Language, v.Male)));
        all.AddRange(ChatterboxVoices().Select(v => new VoiceChoice(v.Id, v.Name, v.Language, v.Male)));
        all.AddRange(EdgeVoices().Select(v => new VoiceChoice(v.Id, v.Name, v.Language, v.Male)));
        try
        {
            all.AddRange(SpeechSynthesizer.AllVoices
                .Select(v => new VoiceChoice(v.Id, v.DisplayName, v.Language, v.Gender == VoiceGender.Male)));
        }
        catch (Exception) { /* no Windows voices */ }
        return all;
    }

    private static bool IsEngineVoice(VoiceChoice v) =>
        v.Id.StartsWith(PiperCatalog.Prefix, StringComparison.Ordinal) || v.Id.StartsWith(KokoroCatalog.Prefix, StringComparison.Ordinal)
        || v.Id.StartsWith(ExpressiveCatalog.Prefix, StringComparison.Ordinal) || EdgeCatalog.IsOnline(v.Id);

    // Selected voice first (an online choice is skipped unless online voices are allowed). Fallback order: the expressive/online
    // engines fall back to Kokoro, then Piper (female first), then Windows voices; Kokoro falls back to Piper, then Windows.
    /// <summary>Returns the ordered list of voices to try: the selected voice (online ones only if allowed), then fallbacks as described above.</summary>
    public static IReadOnlyList<VoiceChoice> Plan(IReadOnlyList<VoiceChoice> voices, string? savedId, bool allowOnline = false)
    {
        var primary = VoicePicker.Choose(voices, savedId);
        if (primary == null) return Array.Empty<VoiceChoice>();
        var plan = new List<VoiceChoice>();
        if (!EdgeCatalog.IsOnline(primary.Id) || allowOnline) plan.Add(primary);
        var fancy = EdgeCatalog.IsOnline(primary.Id) || primary.Id.StartsWith(ExpressiveCatalog.Prefix, StringComparison.Ordinal);
        if (fancy && voices.Where(v => v.Id.StartsWith(KokoroCatalog.Prefix, StringComparison.Ordinal)).OrderByDescending(VoicePicker.Score).FirstOrDefault() is { } kokoro)
            plan.Add(kokoro);
        if ((fancy || primary.Id.StartsWith(KokoroCatalog.Prefix, StringComparison.Ordinal))
            && voices.Where(v => v.Id.StartsWith(PiperCatalog.Prefix, StringComparison.Ordinal)).OrderBy(v => v.Male).ThenByDescending(VoicePicker.Score).FirstOrDefault() is { } piper)
            plan.Add(piper);
        plan.AddRange(voices.Where(v => !IsEngineVoice(v) && v != primary).OrderByDescending(VoicePicker.Score).ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase));
        return plan;
    }

    // Tries each planned voice until one speaks. Cancellation is never treated as a failure.
    /// <summary>Calls <paramref name="speakOne"/> for each planned voice until one succeeds, reporting a fallback through <paramref name="notice"/>; rethrows the first failure if all fail.</summary>
    public static async Task SpeakPlanAsync(IReadOnlyList<VoiceChoice> plan, Func<VoiceChoice, Task> speakOne, Action<string>? notice)
    {
        if (plan.Count == 0) throw new InvalidOperationException("No text-to-speech voice is installed.");
        Exception? first = null; VoiceChoice? firstChoice = null;
        foreach (var choice in plan)
        {
            try
            {
                await speakOne(choice).ConfigureAwait(false);
                if (first != null) notice?.Invoke($"The {VoiceCommands.FirstName(firstChoice!)} voice failed ({first.Message}); using {VoiceCommands.FirstName(choice)} instead.");
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { first ??= e; firstChoice ??= choice; }
        }
        throw first!;
    }

    /// <summary>Speaks the text with the selected voice, falling back through the plan; online voices are used only when allowed in the settings.</summary>
    /// <param name="interactive">When true (test voice, samples), Chatterbox is waited for while it warms up instead of falling back at once.</param>
    public async Task SpeakAsync(string text, VoiceSettings settings, CancellationToken token, Action<string>? notice = null, bool interactive = false)
    {
        var voices = Voices();
        var chosen = VoicePicker.Choose(voices, settings.VoiceId);
        if (chosen != null && EdgeCatalog.IsOnline(chosen.Id) && !settings.AllowOnline)
            notice?.Invoke($"The online voice {VoiceCommands.FirstName(chosen)} is not used because \"Allow online voices\" is off (Settings > Voice settings); a local voice speaks instead.");
        var piper = PiperVoices().ToDictionary(v => v.Id);
        var kokoro = KokoroVoices().ToDictionary(v => v.Id);
        var chatterbox = ChatterboxVoices().ToDictionary(v => v.Id);
        var edge = EdgeVoices().ToDictionary(v => v.Id);
        await SpeakPlanAsync(Plan(voices, settings.VoiceId, settings.AllowOnline), choice =>
            kokoro.TryGetValue(choice.Id, out var k) ? SpeakKokoroAsync(k, text, settings, token)
            : piper.TryGetValue(choice.Id, out var p) ? SpeakPiperAsync(p, text, settings, token)
            : chatterbox.TryGetValue(choice.Id, out var c) ? SpeakChatterboxAsync(c, text, settings, token, interactive)
            : edge.TryGetValue(choice.Id, out var ev) ? (settings.AllowOnline ? SpeakEdgeAsync(ev, text, settings, token) : throw new InvalidOperationException("Online voices are turned off."))
            : SpeakWindowsAsync(choice, text, settings, token), notice);
    }

    // Renders an Edge online voice to an MP3 file (also used by playback). Only the supplied text leaves the machine.
    /// <summary>Renders text to an MP3 through the Edge helper process (75 s base timeout); throws TimeoutException, or InvalidOperationException with a classified message on failure.</summary>
    public async Task RenderEdgeAsync(EdgeVoice voice, string text, double speed, string mp3Path, CancellationToken token)
    {
        var exe = EdgeCatalog.PythonPath(root);
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var arg in EdgeCatalog.Arguments(root, voice, speed, mp3Path)) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("The Edge voice helper could not start.");
        using var registration = token.Register(() => { try { process.Kill(true); } catch (Exception) { /* already exited */ } });
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
        watchdog.CancelAfter(VoiceTimeouts.Of(75));
        using var kill = watchdog.Token.Register(() => { try { process.Kill(true); } catch (Exception) { /* already exited */ } });
        var errors = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        await process.StandardInput.WriteAsync(text);
        process.StandardInput.Close();
        await process.WaitForExitAsync(CancellationToken.None);
        token.ThrowIfCancellationRequested();
        if (watchdog.IsCancellationRequested) throw new TimeoutException("The Microsoft online voice service took too long.");
        if (process.ExitCode != 0 || !File.Exists(mp3Path) || new FileInfo(mp3Path).Length < 200)
            throw new InvalidOperationException(EdgeCatalog.Classify(process.ExitCode == 0 ? 4 : process.ExitCode, await errors));
    }

    private async Task SpeakEdgeAsync(EdgeVoice voice, string text, VoiceSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mp3 = Path.Combine(Path.GetTempPath(), $"myDot-edge-{Guid.NewGuid():N}.mp3");
        try
        {
            await RenderEdgeAsync(voice, text, settings.Speed, mp3, token);
            token.ThrowIfCancellationRequested();
            using var reader = new Mp3FileReader(mp3);
            await PlayAsync(reader, token, (float)Math.Clamp(settings.Volume, 0, 1));
        }
        finally { try { File.Delete(mp3); } catch (IOException) { /* temp file */ } }
    }

    // Automatic replies never wait for the engine to warm up (they fall back at once); Test voice and samples wait.
    private async Task SpeakChatterboxAsync(ChatterboxVoice voice, string text, VoiceSettings settings, CancellationToken token, bool interactive)
    {
        token.ThrowIfCancellationRequested();
        var server = Expressive;
        if (!server.IsReady)
        {
            server.EnsureStarted();
            if (!interactive) throw new InvalidOperationException("Chatterbox is still warming up (about 45 seconds the first time after it is chosen)");
            await server.WaitReadyAsync(TimeSpan.FromSeconds(180), token);
        }
        await foreach (var path in server.SynthesizeAsync(text, voice.Exaggeration, voice.Cfg, VoiceTimeouts.Of(60), token))
        {
            try
            {
                using var reader = new WaveFileReader(path);
                await PlayAsync(reader, token, (float)Math.Clamp(settings.Volume, 0, 1));
            }
            finally { try { File.Delete(path); } catch (IOException) { /* removed with the request */ } }
        }
    }

    // Silent render of a Chatterbox voice for checks: returns per-sentence timing, nothing is played.
    /// <summary>Renders text to per-sentence WAV files in <paramref name="folder"/> without playing them, returning for each the elapsed seconds since start and the audio length in seconds.</summary>
    public async Task<List<(double Elapsed, double Seconds)>> RenderChatterboxAsync(ChatterboxVoice voice, string text, string folder, CancellationToken token)
    {
        var server = Expressive;
        server.EnsureStarted();
        await server.WaitReadyAsync(TimeSpan.FromSeconds(240), token);
        var clock = Stopwatch.StartNew();
        var result = new List<(double, double)>();
        var index = 0;
        await foreach (var path in server.SynthesizeAsync(text, voice.Exaggeration, voice.Cfg, VoiceTimeouts.Of(90), token))
        {
            using var reader = new WaveFileReader(path);
            var seconds = reader.TotalTime.TotalSeconds; reader.Dispose();
            File.Copy(path, Path.Combine(folder, $"{voice.Id[ExpressiveCatalog.Prefix.Length..]}-{index++}.wav"), true);
            result.Add((clock.Elapsed.TotalSeconds, seconds));
        }
        return result;
    }

    // Renders a Kokoro voice to a WAV file with the same arguments used for playback (samples and checks).
    /// <summary>Renders text to <paramref name="wavPath"/> with Kokoro and records a diagnostic trace; throws InvalidOperationException if the engine fails.</summary>
    public async Task RenderKokoroAsync(KokoroVoice voice, string text, double speed, string wavPath, CancellationToken token)
    {
        using var extra = KokoroText.Prepare(root, voice, text);
        using var process = StartKokoro(voice, speed, wavPath, extra.Text, extra.LexiconFile);
        using var registration = token.Register(() => { try { process.Kill(true); } catch (Exception) { /* already exited */ } });
        var errors = process.StandardError.ReadToEndAsync(token);
        _ = process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0 || !File.Exists(wavPath)) throw new InvalidOperationException($"Kokoro failed: {Tail(await errors)}");
        TraceKokoro(extra.Text, wavPath, extra);
    }

    private Process StartKokoro(KokoroVoice voice, double speed, string wavPath, string text, string? extraLexicon)
    {
        var exe = KokoroCatalog.ExePath(root);
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in KokoroCatalog.Arguments(root, voice, speed, wavPath, text, extraLexicon)) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Kokoro could not start.");
    }

    // The whole reply is synthesized first (full-sentence prosody, no starvation), then played from memory.
    private async Task SpeakKokoroAsync(KokoroVoice voice, string text, VoiceSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var wav = await RenderKokoroToTempAsync(voice, text, settings, token);
        try { await PlayWavAsync(wav, settings, token); }
        finally { DeleteQuietly(wav); }
    }

    private async Task<string> RenderKokoroToTempAsync(KokoroVoice voice, string text, VoiceSettings settings, CancellationToken token)
    {
        var wav = Path.Combine(Path.GetTempPath(), $"myDot-tts-{Guid.NewGuid():N}.wav");
        try
        {
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
            watchdog.CancelAfter(VoiceTimeouts.Of(90));
            try { await RenderKokoroAsync(voice, text, settings.Speed, wav, watchdog.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new TimeoutException("Kokoro took too long."); }
            token.ThrowIfCancellationRequested();
            return wav;
        }
        catch { DeleteQuietly(wav); throw; }
    }

    private static void TraceKokoro(string text, string wav, KokoroText prepared)
    {
        try
        {
            using var reader = new WaveFileReader(wav);
            VoiceTrace.Chunk("kokoro", Regex.Matches(text, @"[\p{L}\d]+").Count, reader.TotalTime.TotalSeconds, prepared.DerivedWords, prepared.Unresolved.Count);
        }
        catch (Exception) { /* diagnostics only */ }
    }

    private static async Task PlayWavAsync(string wav, VoiceSettings settings, CancellationToken token)
    {
        using var reader = new AudioFileReader(wav) { Volume = (float)Math.Clamp(settings.Volume, 0, 1) };
        await PlayAsync(reader, token);
    }

    private static void DeleteQuietly(string path) { try { File.Delete(path); } catch (IOException) { /* temp file, removed later */ } }

    // Speaks the chunks of one reply in order. With a Kokoro voice the next chunk is synthesized while the current one plays,
    // so long replies have no gaps; a pipeline failure falls back to the per-chunk path (and its voice fallback) for the rest.
    /// <summary>Speaks the chunks of one reply in order, stopping when <paramref name="proceed"/> returns false.</summary>
    public async Task SpeakChunksAsync(IReadOnlyList<string> chunks, VoiceSettings settings, CancellationToken token, Action<string>? notice, Func<bool> proceed)
    {
        var done = 0;
        var chosen = VoicePicker.Choose(Voices(), settings.VoiceId);
        var kokoro = chosen == null ? null : KokoroVoices().FirstOrDefault(v => v.Id == chosen.Id);
        if (kokoro != null && chunks.Count > 1)
        {
            try
            {
                await SpeechPipeline.RunAsync(chunks, (text, ct) => RenderKokoroToTempAsync(kokoro, text, settings, ct),
                    (wav, ct) => PlayWavAsync(wav, settings, ct), DeleteQuietly, token, proceed, n => done = n);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* continue below with the chunks not yet spoken */ }
        }
        for (var i = done; i < chunks.Count; i++)
        {
            if (!proceed()) return;
            await SpeakAsync(chunks[i], settings, token, notice);
        }
    }
    private static async Task PlayAsync(IWaveProvider source, CancellationToken token, float volume = 1f)
    {
        using var output = new WaveOutEvent { Volume = volume, DesiredLatency = 200, NumberOfBuffers = 4 };
        var finished = new TaskCompletionSource();
        output.PlaybackStopped += (_, e) => { if (e.Exception != null) finished.TrySetException(e.Exception); else finished.TrySetResult(); };
        using var registration = token.Register(() => { try { output.Stop(); } catch (Exception) { /* already stopped */ } finished.TrySetCanceled(token); });
        output.Init(WithLeadIn(source));
        output.Play();
        await finished.Task;
        await Task.Delay(150, token);
    }

    // A short silent lead-in keeps devices that wake up slowly from clipping the first word.
    private static IWaveProvider WithLeadIn(IWaveProvider source)
    {
        try { return new NAudio.Wave.SampleProviders.OffsetSampleProvider(source.ToSampleProvider()) { DelayBy = TimeSpan.FromMilliseconds(120) }.ToWaveProvider(); }
        catch (Exception) { return source; }
    }

    // Renders one voice to a WAV file with the same Piper arguments used for playback (samples and checks).
    /// <summary>Renders text to <paramref name="wavPath"/> with Piper; throws InvalidOperationException if the engine fails.</summary>
    public async Task RenderPiperAsync(PiperVoice voice, string text, double speed, string wavPath, CancellationToken token)
    {
        using var process = StartPiper(voice, speed, wavPath);
        await process.StandardInput.WriteLineAsync(text);
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0 || !File.Exists(wavPath)) throw new InvalidOperationException($"Piper failed: {Tail(await errors)}");
    }

    private Process StartPiper(PiperVoice voice, double speed, string? outputFile)
    {
        var exe = PiperCatalog.ExePath(root);
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in PiperCatalog.Arguments(voice, speed, outputFile)) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Piper could not start.");
    }

    private static string Tail(string text) => text.Length <= 300 ? text.Trim() : text[^300..].Trim();

    // The whole reply is synthesized into memory first, then played, so playback can never starve mid-sentence.
    private async Task SpeakPiperAsync(PiperVoice voice, string text, VoiceSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = StartPiper(voice, settings.Speed, null);
        using var registration = token.Register(() => { try { process.Kill(true); } catch (Exception) { /* already exited */ } });
        var pcm = new MemoryStream();
        try
        {
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(Regex.Replace(text, @"\s+", " "));
            process.StandardInput.Close();
            // A stuck engine must not leave the supervisor silent forever.
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
            watchdog.CancelAfter(VoiceTimeouts.Of(60));
            using var kill = watchdog.Token.Register(() => { try { process.Kill(true); } catch (Exception) { /* already exited */ } });
            await process.StandardOutput.BaseStream.CopyToAsync(pcm, token);
            token.ThrowIfCancellationRequested();
            if (pcm.Length < 2)
            {
                await process.WaitForExitAsync(token);
                throw new InvalidOperationException($"Piper produced no audio: {Tail(await errors)}");
            }
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); } catch (Exception) { /* already exited */ }
        }
        pcm.Position = 0;
        await PlayAsync(new RawSourceWaveStream(pcm, new WaveFormat(voice.SampleRate, 16, 1)), token, (float)Math.Clamp(settings.Volume, 0, 1));
    }

    private static async Task SpeakWindowsAsync(VoiceChoice choice, string text, VoiceSettings settings, CancellationToken token)
    {
        using var synthesizer = new SpeechSynthesizer();
        var voice = SpeechSynthesizer.AllVoices.First(v => v.Id == choice.Id);
        synthesizer.Voice = voice;
        synthesizer.Options.SpeakingRate = Math.Clamp(settings.Speed, 0.5, 2.0);
        using var synthesized = await synthesizer.SynthesizeTextToStreamAsync(text).AsTask(token);
        var bytes = new byte[synthesized.Size];
        using (var input = synthesized.GetInputStreamAt(0))
        using (var reader = new Windows.Storage.Streams.DataReader(input))
        {
            await reader.LoadAsync((uint)synthesized.Size).AsTask(token);
            reader.ReadBytes(bytes);
        }
        token.ThrowIfCancellationRequested();
        using var wave = new WaveFileReader(new MemoryStream(bytes));
        using var output = new WaveOutEvent { Volume = (float)Math.Clamp(settings.Volume, 0, 1) };
        var finished = new TaskCompletionSource();
        output.PlaybackStopped += (_, e) => { if (e.Exception != null) finished.TrySetException(e.Exception); else finished.TrySetResult(); };
        using var registration = token.Register(() => { try { output.Stop(); } catch (Exception) { /* already stopped */ } finished.TrySetCanceled(token); });
        output.Init(wave);
        output.Play();
        await finished.Task;
    }
}

// Queues cleaned replies and speaks them one at a time. Stop() is immediate.
/// <summary>Queues cleaned replies and speaks them one at a time on a background task; <see cref="Stop"/> takes effect immediately. Replies are skipped while the microphone is in use.</summary>
internal sealed class VoiceController
{
    private readonly object gate = new();
    private readonly VoiceEngine engine;
    private readonly Queue<string[]> pending = new();
    private readonly Func<bool> blocked;
    private readonly Action<string> report;
    private CancellationTokenSource? current;
    private bool pumping, reportedMissing, reportedFallback;
    private long stopEpoch;

    /// <summary>Current settings; replaced by <see cref="Apply"/>.</summary>
    public VoiceSettings Settings { get; private set; }
    /// <summary>True while a reply is queued or being spoken.</summary>
    public bool Speaking { get { lock (gate) return pumping || current != null; } }
    /// <summary>Raised when speaking or settings state changes; may fire on a background thread.</summary>
    public event Action? StateChanged;

    /// <param name="blocked">Returns true while speech must not start (microphone open or being transcribed).</param>
    /// <param name="report">Receives user-visible notices such as fallbacks or missing voices.</param>
    public VoiceController(string root, Func<bool> blocked, Action<string> report)
    {
        Settings = VoiceSettings.Load(root);
        VoiceTimeouts.Favor = Settings.FavorCompleteness;
        VoiceTrace.Root = root;
        this.blocked = blocked;
        this.report = report;
        Root = root;
        engine = new VoiceEngine(root);
    }
    private string Root { get; }

    /// <summary>All available voices.</summary>
    public IReadOnlyList<VoiceChoice> Voices() => engine.Voices();
    /// <summary>The voice that would be used for the current settings.</summary>
    public VoiceChoice? Selected() => VoicePicker.Choose(engine.Voices(), Settings.VoiceId);

    /// <summary>Adopts and saves new settings; stops speech if disabled and prewarms Chatterbox if it is selected.</summary>
    public void Apply(VoiceSettings next)
    {
        Settings = next;
        VoiceTimeouts.Favor = next.FavorCompleteness;
        next.Save(Root);
        if (!next.Enabled) Stop();
        else if (Selected()?.Id.StartsWith(ExpressiveCatalog.Prefix, StringComparison.Ordinal) == true) { try { engine.PrewarmChatterbox(); } catch (Exception) { /* falls back when speaking */ } }
        StateChanged?.Invoke();
    }

    // Replies arriving while the microphone is open or being transcribed are not spoken (they stay on screen).
    /// <summary>Cleans, chunks and queues a reply for speech; ignored when speech is off or blocked. At most two replies stay queued (oldest dropped).</summary>
    public void Enqueue(string reply)
    {
        if (!Settings.Enabled || blocked()) return;
        var spoken = VoiceText.Chunks(VoiceText.Clean(reply));
        if (spoken.Count == 0) return;
        lock (gate)
        {
            // The limit counts whole replies; a long reply is never cut by it.
            while (pending.Count >= 2) pending.Dequeue();
            pending.Enqueue(spoken.ToArray());
            if (pumping) return;
            pumping = true;
        }
        StateChanged?.Invoke();
        _ = Task.Run(Pump);
    }

    // The user asked for the greeting, so it is spoken even when spoken replies are off; still never while the microphone is busy.
    /// <summary>Queues the spoken greeting even if replies are off; returns false when blocked by the microphone.</summary>
    public bool EnqueueGreeting()
    {
        if (blocked()) return false;
        lock (gate)
        {
            pending.Enqueue(new[] { VoiceGreeting.SpokenText });
            if (pumping) return true;
            pumping = true;
        }
        StateChanged?.Invoke();
        _ = Task.Run(Pump);
        return true;
    }

    /// <summary>Immediately cancels current speech and clears the queue.</summary>
    public void Stop()
    {
        CancellationTokenSource? active;
        lock (gate) { stopEpoch++; pending.Clear(); active = current; }
        try { active?.Cancel(); } catch (ObjectDisposedException) { }
        StateChanged?.Invoke();
    }

    /// <summary>The underlying engine.</summary>
    public VoiceEngine Engine => engine;

    /// <summary>Stops any speech and speaks a short test phrase with the candidate settings, even if replies are off.</summary>
    public Task TestAsync(VoiceSettings candidate)
    {
        Stop();
        return SpeakOneAsync("Hello John. This is my voice. All systems are running.", candidate, report: true, interactive: true);
    }

    /// <summary>Stops speech and releases the engine.</summary>
    public void Shutdown() { Stop(); engine.Dispose(); }

    private async Task Pump()
    {
        try
        {
            while (true)
            {
                string[] next; long epoch;
                lock (gate) { if (pending.Count == 0) { pumping = false; break; } next = pending.Dequeue(); epoch = stopEpoch; }
                if (next.Length > 1)
                {
                    lock (gate) { if (epoch != stopEpoch) continue; }
                    if (blocked() || !Settings.Enabled) { lock (gate) pending.Clear(); continue; }
                    await SpeakReplyAsync(next, epoch);
                    continue;
                }
                foreach (var chunk in next)
                {
                    lock (gate) { if (epoch != stopEpoch) break; }
                    if (blocked() || (!Settings.Enabled && chunk != VoiceGreeting.SpokenText)) { lock (gate) pending.Clear(); break; }
                    await SpeakOneAsync(chunk, Settings, report: true, epoch);
                }
            }
        }
        finally { lock (gate) pumping = false; StateChanged?.Invoke(); }
    }

    // Supervisor-driven audition: speaks a named sample in each given voice (settings otherwise unchanged). Stop() ends it; never while blocked (mic open).
    /// <summary>Speaks a sample in each given voice in the background; returns false if blocked or no voices were given. <see cref="Stop"/> ends it.</summary>
    public bool StartSamples(IReadOnlyList<VoiceChoice> voices)
    {
        if (blocked() || voices.Count == 0) return false;
        Stop();
        long epoch;
        lock (gate) { epoch = stopEpoch; pumping = true; }
        StateChanged?.Invoke();
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var voice in voices)
                {
                    lock (gate) { if (epoch != stopEpoch) break; }
                    if (blocked()) break;
                    var candidate = Settings.Copy();
                    candidate.VoiceId = voice.Id;
                    candidate.Enabled = true;
                    await SpeakOneAsync(VoiceCommands.SampleText(voice), candidate, report: true, epoch, interactive: true);
                }
            }
            finally { lock (gate) pumping = false; StateChanged?.Invoke(); }
        });
        return true;
    }

    private async Task SpeakReplyAsync(string[] chunks, long epoch)
    {
        using var source = new CancellationTokenSource();
        lock (gate)
        {
            current = source;
            if (epoch != stopEpoch) source.Cancel();
        }
        StateChanged?.Invoke();
        try
        {
            await engine.SpeakChunksAsync(chunks, Settings, source.Token, message =>
            {
                if (reportedFallback) return;
                reportedFallback = true;
                this.report(message);
            }, () => { lock (gate) { if (epoch != stopEpoch) return false; } return !blocked() && Settings.Enabled; });
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!reportedMissing) { reportedMissing = true; this.report($"Voice output unavailable: {e.Message} Replies stay on screen."); }
        }
        finally { lock (gate) { if (ReferenceEquals(current, source)) current = null; } StateChanged?.Invoke(); }
    }

    private async Task SpeakOneAsync(string text, VoiceSettings settings, bool report, long? epoch = null, bool interactive = false)
    {
        using var source = new CancellationTokenSource();
        lock (gate)
        {
            current = source;
            // A Stop that landed between dequeue and playback must still win.
            if (epoch != null && epoch != stopEpoch) source.Cancel();
        }
        StateChanged?.Invoke();
        try
        {
            await engine.SpeakAsync(text, settings, source.Token, message =>
            {
                if (reportedFallback) return;
                reportedFallback = true;
                this.report(message);
            }, interactive);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (report)
        {
            if (!reportedMissing) { reportedMissing = true; this.report($"Voice output unavailable: {e.Message} Replies stay on screen."); }
        }
        finally { lock (gate) { if (ReferenceEquals(current, source)) current = null; } StateChanged?.Invoke(); }
    }
}

// Synthesizes chunk N+1 while chunk N plays. Pure orchestration so it can be tested with fakes (no audio).
/// <summary>Overlaps synthesis of the next chunk with playback of the current one.</summary>
internal static class SpeechPipeline
{
    /// <summary>Synthesizes and plays chunks in order; <paramref name="dispose"/> releases each synthesized item, <paramref name="proceed"/> can stop early, and <paramref name="played"/> reports how many chunks finished.</summary>
    public static async Task RunAsync<T>(IReadOnlyList<string> chunks, Func<string, CancellationToken, Task<T>> synthesize,
        Func<T, CancellationToken, Task> play, Action<T> dispose, CancellationToken token, Func<bool>? proceed = null, Action<int>? played = null)
    {
        if (chunks.Count == 0) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<T>? next = Task.Run(() => synthesize(chunks[0], cts.Token), cts.Token);
        try
        {
            for (var i = 0; i < chunks.Count; i++)
            {
                var item = await next!.ConfigureAwait(false);
                next = null;
                try
                {
                    if (proceed != null && !proceed()) return;
                    token.ThrowIfCancellationRequested();
                    if (i + 1 < chunks.Count) { var text = chunks[i + 1]; next = Task.Run(() => synthesize(text, cts.Token), cts.Token); }
                    await play(item, token).ConfigureAwait(false);
                    played?.Invoke(i + 1);
                }
                finally { dispose(item); }
            }
        }
        finally
        {
            cts.Cancel();
            if (next != null) { try { dispose(await next.ConfigureAwait(false)); } catch (Exception) { /* cancelled or failed, nothing to clean */ } }
        }
    }
}