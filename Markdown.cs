using System.Text;
using System.Text.RegularExpressions;

namespace MyDot;

/// <summary>A run of text with inline formatting flags.</summary>
internal sealed record MdSpan(string Text, bool Bold = false, bool Italic = false, bool Code = false);
/// <summary>One rendered line: a prefix (indent, bullet or number), its spans, and whether it is fenced code or a heading.</summary>
internal sealed record MdLine(string Prefix, List<MdSpan> Spans, bool Code = false, bool Heading = false);

// Small markdown subset for the Conversation tab: blockquotes, headings, bullets, bold, italic, inline and fenced code.
internal static partial class Markdown
{
    [GeneratedRegex(@"\[([^\]\r\n]+)\]\((https?://[^)\s]+)\)")] private static partial Regex Link();
    [GeneratedRegex(@"^(?:\s*>)+ ?")] private static partial Regex Quote();
    [GeneratedRegex(@"^(\s*)([-*+])\s+(.*)$")] private static partial Regex Bullet();
    [GeneratedRegex(@"^(\s*)(\d+[.)])\s+(.*)$")] private static partial Regex Numbered();
    [GeneratedRegex(@"^\s*#{1,6}\s+(.*?)\s*#*\s*$")] private static partial Regex Heading();
    [GeneratedRegex(@"^\s*([-*_])(\s*\1){2,}\s*$")] private static partial Regex Rule();

    /// <summary>Parses the markdown subset into display lines; strips quote markers, turns rules into a line of box characters and trims trailing blank lines.</summary>
    internal static List<MdLine> Parse(string text)
    {
        var lines = new List<MdLine>();
        var fenced = false;
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = Quote().Replace(raw, "");
            while (Quote().IsMatch(line)) line = Quote().Replace(line, "");
            if (line.TrimStart().StartsWith("```")) { fenced = !fenced; continue; }
            if (fenced) { lines.Add(new("", new() { new(line, Code: true) }, Code: true)); continue; }
            if (Rule().IsMatch(line)) { lines.Add(new("", new() { new(new string('\u2500', 24)) })); continue; }
            var h = Heading().Match(line);
            if (h.Success) { lines.Add(new("", Inline(h.Groups[1].Value, forceBold: true), Heading: true)); continue; }
            var b = Bullet().Match(line);
            if (b.Success) { lines.Add(new(new string(' ', Math.Min(b.Groups[1].Length, 8)) + "\u2022 ", Inline(b.Groups[3].Value))); continue; }
            var n = Numbered().Match(line);
            if (n.Success) { lines.Add(new(new string(' ', Math.Min(n.Groups[1].Length, 8)) + n.Groups[2].Value + " ", Inline(n.Groups[3].Value))); continue; }
            lines.Add(new("", Inline(line.TrimEnd())));
        }
        while (lines.Count > 0 && lines[^1].Spans.All(s => s.Text.Length == 0) && !lines[^1].Code) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>Renders the markdown as plain text with no formatting (prefixes kept, links shown as "text (url)").</summary>
    internal static string Plain(string text) =>
        string.Join("\n", Parse(text).Select(l => l.Prefix + string.Concat(l.Spans.Select(s => s.Text))));

    private static List<MdSpan> Inline(string text, bool forceBold = false)
    {
        text = Link().Replace(text, "$1 ($2)");
        var spans = new List<MdSpan>();
        var plain = new StringBuilder();
        void Flush() { if (plain.Length > 0) { spans.Add(new(plain.ToString(), forceBold)); plain.Clear(); } }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i) { Flush(); spans.Add(new(text[(i + 1)..end], forceBold, Code: true)); i = end; continue; }
            }
            else if ((c == '*' || c == '_') && i + 1 < text.Length && text[i + 1] == c)
            {
                var end = text.IndexOf(new string(c, 2), i + 2, StringComparison.Ordinal);
                if (end > i + 2) { Flush(); spans.Add(new(Strip(text[(i + 2)..end]), true)); i = end + 1; continue; }
                i++; continue; // unmatched marker: never show it literally
            }
            else if (c == '*' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1])) { Flush(); spans.Add(new(Strip(text[(i + 1)..end]), forceBold, true)); i = end; continue; }
                continue;
            }
            plain.Append(c);
        }
        Flush();
        return spans;
    }

    private static string Strip(string s) => s.Replace("**", "").Replace("`", "");
}
