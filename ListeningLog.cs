// Encrypted per-day transcript log for always-on listening, stored locally and readable only by this Windows account.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyDot;

/// <summary>Result of reading a day's log: the formatted text, entry counts, and whether output was truncated.</summary>
/// <param name="Entries">Readable entries seen for the day.</param>
/// <param name="MatchedEntries">Entries that passed the time and query filters.</param>
/// <param name="Corrupt">Records that could not be decrypted or parsed.</param>
internal sealed record LogReadResult(string Text, int Entries, int MatchedEntries, bool Truncated, int Corrupt);

// Daily encrypted transcript log. Each record is AES-256-GCM sealed (date as associated data) with a key that is
// itself protected by DPAPI (CurrentUser), so the files are useless off this account. Records are
// length(4, LE) | nonce(12) | tag(16) | ciphertext.
/// <summary>Append-only encrypted daily log (one file per local day). Safe to use from multiple threads.</summary>
internal sealed class ListeningLog
{
    private const int NonceSize = 12, TagSize = 16, MaxRecord = 64 * 1024;
    /// <summary>Approximate cap on characters returned by <see cref="ReadDay"/>; further matches are counted but not included.</summary>
    public const int MaxReadChars = 2_000_000;
    private readonly object gate = new();
    private readonly HashSet<string> repaired = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? key;

    /// <summary>Folder holding the daily log files and the protected key.</summary>
    public string Directory { get; }
    /// <summary>Uses <paramref name="directory"/> for the logs, creating it if needed.</summary>
    public ListeningLog(string directory) { Directory = directory; System.IO.Directory.CreateDirectory(directory); }

    private string PathFor(DateOnly day) => Path.Combine(Directory, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
    private string KeyPath => Path.Combine(Directory, "key.bin");

    private byte[] Key()
    {
        lock (gate) return LoadKey();
    }

    /// <summary>Set when the protected key could not be read and was replaced, which makes older logs unreadable; null otherwise.</summary>
    public string? KeyWarning { get; private set; }

    private byte[] LoadKey()
    {
        if (key != null) return key;
        try
        {
            if (File.Exists(KeyPath)) return key = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), "myDot listening"u8.ToArray(), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            // A new key makes older logs unreadable; keep the old key file aside and say so, never silently mix them.
            try { File.Move(KeyPath, KeyPath + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* overwritten below */ }
            KeyWarning = "The listening key was unreadable; a new key was created and older logs cannot be decrypted.";
        }
        var fresh = RandomNumberGenerator.GetBytes(32);
        var temporary = KeyPath + ".tmp";
        File.WriteAllBytes(temporary, ProtectedData.Protect(fresh, "myDot listening"u8.ToArray(), DataProtectionScope.CurrentUser));
        File.Move(temporary, KeyPath, true);
        return key = fresh;
    }

    internal static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value) builder.Append(c is '\r' or '\n' or '\t' or '\u2028' or '\u2029' || char.IsControl(c) ? ' ' : c);
        return builder.ToString().Trim();
    }

    /// <summary>Appends and flushes one encrypted entry to the log for the local day of <paramref name="when"/>; tabs and control characters in the fields are replaced by spaces and oversized text is cut to fit one record.</summary>
    public void Append(DateTimeOffset when, string source, string context, string text)
    {
        var line = string.Join('\t', when.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture), Sanitize(source), Sanitize(context), Sanitize(text));
        var day = DateOnly.FromDateTime(when.LocalDateTime);
        var plain = Encoding.UTF8.GetBytes(line);
        if (plain.Length + NonceSize + TagSize > MaxRecord)
        {
            var cut = MaxRecord - NonceSize - TagSize - 8;
            while (cut > 0 && (plain[cut] & 0xC0) == 0x80) cut--;
            plain = plain[..cut];
        }
        lock (gate)
        {
            var path = PathFor(day);
            if (repaired.Add(path)) RepairTail(path, day);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var cipher = new byte[plain.Length];
            var tag = new byte[TagSize];
            using (var gcm = new AesGcm(Key(), TagSize)) gcm.Encrypt(nonce, plain, cipher, tag, Aad(day));
            var record = new byte[4 + NonceSize + TagSize + cipher.Length];
            BitConverter.TryWriteBytes(record.AsSpan(0, 4), NonceSize + TagSize + cipher.Length);
            nonce.CopyTo(record, 4); tag.CopyTo(record, 4 + NonceSize); cipher.CopyTo(record, 4 + NonceSize + TagSize);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(record);
            stream.Flush(flushToDisk: true);
        }
    }

    private static byte[] Aad(DateOnly day) => Encoding.ASCII.GetBytes(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    // Cuts off a torn final record (crash mid-write) so later appends stay readable.
    private void RepairTail(string path, DateOnly day)
    {
        if (!File.Exists(path)) return;
        long good = 0;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            var header = new byte[4];
            while (stream.Position + 4 <= stream.Length)
            {
                stream.ReadExactly(header);
                var length = BitConverter.ToInt32(header);
                if (length < NonceSize + TagSize || length > MaxRecord || stream.Position + length > stream.Length) break;
                stream.Position += length;
                good = stream.Position;
            }
            if (good < stream.Length) stream.SetLength(good);
        }
        catch (IOException) { /* leave as is; reads skip bad records */ }
    }

    private IEnumerable<(string? Line, bool Corrupt)> Records(DateOnly day)
    {
        var path = PathFor(day);
        if (!File.Exists(path)) yield break;
        byte[] all;
        lock (gate)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            all = new byte[stream.Length];
            stream.ReadExactly(all);
        }
        var cipherKey = Key();
        var at = 0;
        while (at + 4 <= all.Length)
        {
            var length = BitConverter.ToInt32(all, at);
            if (length < NonceSize + TagSize || length > MaxRecord || at + 4 + length > all.Length) { yield return (null, true); yield break; }
            var nonce = all.AsSpan(at + 4, NonceSize);
            var tag = all.AsSpan(at + 4 + NonceSize, TagSize);
            var cipher = all.AsSpan(at + 4 + NonceSize + TagSize, length - NonceSize - TagSize);
            var plain = new byte[cipher.Length];
            string? line = null;
            var corrupt = false;
            try { using var gcm = new AesGcm(cipherKey, TagSize); gcm.Decrypt(nonce, cipher, tag, plain, Aad(day)); line = Encoding.UTF8.GetString(plain); }
            catch (CryptographicException) { corrupt = true; }
            yield return (line, corrupt);
            at += 4 + length;
        }
    }

    // Decrypted entries for one local day as "[HH:mm:ss] context: text" lines, optionally limited by local time and a text query.
    public LogReadResult ReadDay(DateOnly day, TimeOnly? start = null, TimeOnly? end = null, string? query = null)
    {
        var text = new StringBuilder();
        int entries = 0, matched = 0, corrupt = 0;
        var truncated = false;
        foreach (var (line, bad) in Records(day))
        {
            if (bad) { corrupt++; continue; }
            var parts = line!.Split('\t', 4);
            if (parts.Length < 4 || !DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var when)) { corrupt++; continue; }
            entries++;
            var local = TimeOnly.FromDateTime(when.LocalDateTime);
            if (start is { } s && local < s) continue;
            if (end is { } e && local > e) continue;
            if (!string.IsNullOrEmpty(query) && !parts[3].Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            matched++;
            if (text.Length > MaxReadChars) { truncated = true; continue; }
            text.Append('[').Append(local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("] ")
                .Append(parts[2].Length > 0 ? parts[2] + ": " : "").Append(parts[3]).Append('\n');
        }
        return new LogReadResult(text.ToString(), entries, matched, truncated, corrupt);
    }

    /// <summary>Lists the local days that have a log file, oldest first.</summary>
    public IReadOnlyList<DateOnly> Days() =>
        System.IO.Directory.GetFiles(Directory, "????-??-??.log").Select(f => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", out var d) ? d : (DateOnly?)null)
            .Where(d => d != null).Select(d => d!.Value).Order().ToList();

    // Deletes logs older than 365 days by their date. Returns the number removed.
    public int ApplyRetention(DateOnly today)
    {
        var removed = 0;
        lock (gate)
            foreach (var day in Days())
                if (today.DayNumber - day.DayNumber > ListeningSettings.RetentionDays)
                    try { File.Delete(PathFor(day)); repaired.Remove(PathFor(day)); removed++; } catch (IOException) { }
        return removed;
    }

    /// <summary>Deletes one day's log file; returns false if there was none.</summary>
    public bool DeleteDay(DateOnly day)
    {
        lock (gate)
        {
            var path = PathFor(day);
            repaired.Remove(path);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>Deletes every daily log file (the key file is kept); returns the number removed.</summary>
    public int DeleteAll()
    {
        var removed = 0;
        lock (gate)
        {
            repaired.Clear();
            foreach (var day in Days()) try { File.Delete(PathFor(day)); removed++; } catch (IOException) { }
        }
        return removed;
    }
}
