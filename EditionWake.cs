// Wake-name matching for non-default editions.

namespace MyDot;

// Wake matching for non-default editions: the edition's wake names, exactly, at the start of a segment or clause (optionally after a
// filler such as "hey"). The default edition keeps the tuned Cortana matcher in WakeWord.
/// <summary>Matches the current edition's wake names at the start of a transcript.</summary>
internal static class EditionWake
{
    private static readonly string[] Fillers = ["hey", "hi", "ok", "okay", "hello", "yo"];

    /// <summary>Returns the matched wake name and the remaining request text, or null if the text does not start with a wake name.</summary>
    public static WakeMatch? Match(string text)
    {
        var i = SkipNonWord(text, 0);
        foreach (var filler in Fillers)
        {
            if (!StartsWithWord(text, i, filler)) continue;
            var next = SkipNonWord(text, i + filler.Length);
            if (next < text.Length) { i = next; }
            break;
        }
        foreach (var name in Edition.Current.WakeNames)
            if (StartsWithWord(text, i, name))
            {
                var end = i + name.Length;
                return new WakeMatch(name, text[end..].TrimStart(' ', '\t', ',', ':', ';', '.', '-', '!', '?', '…', '—', '–').Trim(), end);
            }
        return null;
    }

    private static int SkipNonWord(string text, int from)
    {
        while (from < text.Length && !char.IsLetterOrDigit(text[from])) from++;
        return from;
    }

    private static bool StartsWithWord(string text, int at, string word) =>
        at + word.Length <= text.Length
        && string.Compare(text, at, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0
        && (at + word.Length == text.Length || !char.IsLetterOrDigit(text[at + word.Length]));
}
