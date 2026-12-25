// Local screenshot redaction logic: secret-pattern matching, window blocklist, OCR-based region detection and black-box painting.
using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MyDot;

// Backlog B2: screenshots are checked and redacted locally, without a model, before any image can reach an engine.
// This file is pure logic (no capture, no OCR engine) so it can be tested with fixtures.

/// <summary>One OCR word and its bounding box in image pixels.</summary>
internal sealed record OcrWord(string Text, Rectangle Box);
/// <summary>One OCR text line made of words.</summary>
internal sealed record OcrLine(string Text, IReadOnlyList<OcrWord> Words);
/// <summary>An image rectangle to black out, tagged with the category that triggered it.</summary>
internal sealed record RedactionRegion(Rectangle Box, string Category);
/// <summary>A character range within a string that matched a secret category.</summary>
internal sealed record TextSpan(int Start, int Length, string Category);

// The seam for extra detectors, such as the local private-information model (PrivacyRegionDetector): any detector that can look at the image and the OCR result and return regions to black out.
/// <summary>Finds regions of an image that should be blacked out.</summary>
internal interface IRegionDetector
{
    /// <summary>Short detector name reported in results.</summary>
    string Name { get; }
    /// <summary>Returns regions to redact for the image and its OCR lines.</summary>
    IReadOnlyList<RedactionRegion> Detect(Bitmap image, IReadOnlyList<OcrLine> lines);
}

/// <summary>Regex and heuristic rules that find secret-looking text (emails, keys, tokens, card numbers and similar).</summary>
internal static partial class SecretPatterns
{
    private static readonly (string Category, Regex Rx)[] Rules =
    {
        ("email", new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.Compiled)),
        ("private-key", new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled)),
        ("jwt", new(@"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{5,}", RegexOptions.Compiled)),
        ("key-prefix", new(@"\b(?:gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|sk-[A-Za-z0-9_\-]{16,}|sk_(?:live|test)_[A-Za-z0-9]{10,}|rk_live_[A-Za-z0-9]{10,}|xox[abprs]-[A-Za-z0-9\-]{10,}|AIza[0-9A-Za-z_\-]{30,}|glpat-[A-Za-z0-9_\-]{16,}|npm_[A-Za-z0-9]{30,}|SG\.[A-Za-z0-9_\-]{16,}\.[A-Za-z0-9_\-]{16,})", RegexOptions.Compiled)),
        ("url-secret", new(@"[?&;](?:access_token|token|api_?key|key|secret|password|passwd|pwd|sig|signature|code)=[^\s&]{4,}", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
        ("ssn", new(@"\b\d{3}-\d{2}-\d{4}\b", RegexOptions.Compiled)),
        ("iban", new(@"\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){3,7}(?: ?[A-Z0-9]{1,4})?\b", RegexOptions.Compiled)),
        ("masked-run", new(@"[•●∙·*]{4,}", RegexOptions.Compiled)),
        ("labelled-secret", new(@"(?:password|passwd|passcode|pass phrase|passphrase|pwd|pin code|secret|token|api[ _\-]?key|apikey|access key|client secret|credentials?)\s*(?:is|=|:)\s*(?<v>\S+)", RegexOptions.Compiled | RegexOptions.IgnoreCase)),
    };
    private static readonly Regex Card = new(@"(?<![\d])\d(?:[ \-]?\d){12,18}(?![\d])", RegexOptions.Compiled);
    private static readonly Regex Phone = new(@"(?<![\w])\+?\d[\d ().\-]{8,16}\d(?![\w])", RegexOptions.Compiled);
    private static readonly Regex Token = new(@"[A-Za-z0-9+/_=\-]{20,}", RegexOptions.Compiled);
    private static readonly Regex LabelAtEnd = new(@"(?:password|passwd|passcode|passphrase|pwd|secret|token|api[ _\-]?key|apikey)\s*:?\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>True when the line ends with a label such as "password:" whose value is expected on the next line.</summary>
    public static bool LabelEndsLine(string line) => LabelAtEnd.IsMatch(line);

    /// <summary>Luhn checksum test for a string of digits; requires at least 13 digits.</summary>
    public static bool Luhn(string digits)
    {
        var sum = 0; var alt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (alt) { d *= 2; if (d > 9) d -= 9; }
            sum += d; alt = !alt;
        }
        return digits.Length >= 13 && sum % 10 == 0;
    }

    /// <summary>Shannon entropy of the string in bits per character (0 for an empty string).</summary>
    public static double Entropy(string s)
    {
        if (s.Length == 0) return 0;
        var total = 0.0;
        foreach (var g in s.GroupBy(c => c))
        {
            var p = (double)g.Count() / s.Length;
            total -= p * Math.Log2(p);
        }
        return total;
    }

    /// <summary>Returns every span of <paramref name="text"/> that looks like a secret; spans from different rules may overlap.</summary>
    public static IReadOnlyList<TextSpan> Find(string text)
    {
        var spans = new List<TextSpan>();
        foreach (var (category, rx) in Rules)
            foreach (Match m in rx.Matches(text))
            {
                var g = category == "labelled-secret" ? m.Groups["v"] : m.Groups[0];
                spans.Add(new TextSpan(g.Index, g.Length, category));
            }
        foreach (Match m in Card.Matches(text))
        {
            var digits = new string(m.Value.Where(char.IsDigit).ToArray());
            if (digits.Length is >= 13 and <= 19 && Luhn(digits)) spans.Add(new TextSpan(m.Index, m.Length, "card-number"));
        }
        foreach (Match m in Phone.Matches(text))
        {
            var digits = m.Value.Count(char.IsDigit);
            if (digits is >= 10 and <= 15 && !spans.Any(s => Overlaps(s, m.Index, m.Length)))
                spans.Add(new TextSpan(m.Index, m.Length, "phone"));
        }
        foreach (Match m in Token.Matches(text))
        {
            var v = m.Value;
            if (spans.Any(s => Overlaps(s, m.Index, m.Length))) continue;
            // Long random-looking strings: needs letters and digits and high entropy so words, paths and versions are left alone.
            if (v.Any(char.IsLetter) && v.Any(char.IsDigit) && Entropy(v) >= 3.6 && v.Distinct().Count() >= 12)
                spans.Add(new TextSpan(m.Index, m.Length, "high-entropy"));
        }
        return spans;
    }

    private static bool Overlaps(TextSpan s, int start, int length) => s.Start < start + length && start < s.Start + s.Length;
}

/// <summary>Decides which windows are never shown, by process name, title fragment or a user list.</summary>
internal static class WindowBlocklist
{
    // Whole windows that are never shown: password managers, credential prompts, remote or virtual desktops (not inspectable),
    // and private or sign-in browsing. Coarse on purpose: a false block costs one placeholder, a miss leaks a screen.
    public static readonly string[] Processes =
    {
        "keepass", "keepassxc", "1password", "bitwarden", "lastpass", "dashlane", "enpass", "nordpass", "roboform", "keeper", "proton pass", "protonpass",
        "credentialuibroker", "logonui", "consent", "lockapp", "securityhealthui", "windowsterminalbroker",
        "mstsc", "msrdc", "vmconnect", "vmware", "vmplayer", "virtualboxvm", "parsecd", "anydesk", "teamviewer", "rdcman"
    };
    public static readonly string[] TitleFragments =
    {
        "inprivate", "incognito", "private browsing", "sign in", "sign-in", "log in", "login", "password", "passkey", "credential",
        "windows security", "authenticator", "one-time code", "two-step", "2-step", "verification code", "remote desktop", "bank"
    };

    /// <summary>Returns why a window is blocked ("app:", "title:" or "user-list"), or null when it is allowed. Matching is case-insensitive.</summary>
    public static string? Reason(string process, string title, IEnumerable<string>? extra = null)
    {
        var p = (process ?? "").Trim().ToLowerInvariant();
        var t = (title ?? "").Trim().ToLowerInvariant();
        foreach (var name in Processes) if (p == name || p.StartsWith(name + ".", StringComparison.Ordinal)) return "app:" + name;
        foreach (var f in TitleFragments) if (t.Contains(f)) return "title:" + f;
        if (extra != null)
            foreach (var raw in extra)
            {
                var e = raw.Trim().ToLowerInvariant();
                if (e.Length == 0) continue;
                if (p == e || t.Contains(e)) return "user-list";
            }
        return null;
    }
}

/// <summary>Detector that applies <see cref="SecretPatterns"/> to OCR lines and returns the boxes of matching words.</summary>
internal sealed class PatternDetector : IRegionDetector
{
    public string Name => "patterns";
    private const int Margin = 3;

    public IReadOnlyList<RedactionRegion> Detect(Bitmap image, IReadOnlyList<OcrLine> lines)
    {
        var regions = new List<RedactionRegion>();
        for (var li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            var text = new System.Text.StringBuilder();
            var starts = new int[line.Words.Count];
            for (var i = 0; i < line.Words.Count; i++)
            {
                if (i > 0) text.Append(' ');
                starts[i] = text.Length; text.Append(line.Words[i].Text);
            }
            var s = text.ToString();
            foreach (var span in SecretPatterns.Find(s))
                for (var i = 0; i < line.Words.Count; i++)
                    if (starts[i] < span.Start + span.Length && span.Start < starts[i] + line.Words[i].Text.Length)
                        regions.Add(new RedactionRegion(Grow(line.Words[i].Box), span.Category));
            // "Password:" on one line with the value on the next.
            if (SecretPatterns.LabelEndsLine(s) && li + 1 < lines.Count)
                foreach (var w in lines[li + 1].Words) regions.Add(new RedactionRegion(Grow(w.Box), "labelled-secret"));
        }
        return regions;
    }

    private static Rectangle Grow(Rectangle r) => Rectangle.Inflate(r, Margin, Margin);
}

/// <summary>Paints redaction regions onto images.</summary>
internal static class ImageRedactor
{
    /// <summary>Fills each region (clipped to the image) with solid black, modifying the bitmap in place.</summary>
    public static void Paint(Bitmap image, IEnumerable<RedactionRegion> regions)
    {
        using var g = Graphics.FromImage(image);
        foreach (var r in regions) g.FillRectangle(Brushes.Black, Rectangle.Intersect(r.Box, new Rectangle(0, 0, image.Width, image.Height)));
    }

    /// <summary>Creates a black image (at least 320x80) with white text, used in place of content that must not be shown.</summary>
    public static Bitmap Placeholder(int width, int height, string text)
    {
        var bmp = new Bitmap(Math.Max(width, 320), Math.Max(height, 80));
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Black);
        using var font = new Font("Segoe UI", 14, FontStyle.Bold);
        g.DrawString(text, font, Brushes.White, new RectangleF(12, 12, bmp.Width - 24, bmp.Height - 24));
        return bmp;
    }

    /// <summary>Counts regions per category.</summary>
    public static Dictionary<string, int> Counts(IEnumerable<RedactionRegion> regions) =>
        regions.GroupBy(r => r.Category).ToDictionary(g => g.Key, g => g.Count());
}
