using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MyDot;

internal sealed record LogReadResult(string Text, int Entries, int MatchedEntries, bool Truncated, int Corrupt);

// Daily encrypted transcript log. Each record is AES-256-GCM sealed (date as associated data) with a key that is
// itself protected by DPAPI (CurrentUser), so the files are useless off this account. Records are
// length(4, LE) | nonce(12) | tag(16) | ciphertext.
internal sealed class ListeningLog
{
    private const int NonceSize = 12, TagSize = 16, MaxRecord = 64 * 1024;
    public const int MaxReadChars = 2_000_000;
    private readonly object gate = new();
    private readonly HashSet<string> repaired = new(StringComparer.OrdinalIgnoreCase);
    private byte[]? key;

    public string Directory { get; }
    public ListeningLog(string directory) { Directory = directory; System.IO.Directory.CreateDirectory(directory); }

    private string PathFor(DateOnly day) => Path.Combine(Directory, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
    private string KeyPath => Path.Combine(Directory, "key.bin");

    private byte[] Key()
    {
        lock (gate) return LoadKey();
    }

    private byte[] LoadKey()
    {
        if (key != null) return key;
        try
        {
            if (File.Exists(KeyPath)) return key = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), "myDot listening"u8.ToArray(), DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException) { /* key unreadable: a new key makes older logs unreadable, never silently mixes them */ }
        var fresh = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(KeyPath, ProtectedData.Protect(fresh, "myDot listening"u8.ToArray(), DataProtectionScope.CurrentUser));
        return key = fresh;
    }

    internal static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value) builder.Append(c is '\r' or '\n' or '\t' or '\u2028' or '\u2029' || char.IsControl(c) ? ' ' : c);
        return builder.ToString().Trim();
    }

    public void Append(DateTimeOffset when, string source, string context, string text)
    {
        var line = string.Join('\t', when.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture), Sanitize(source), Sanitize(context), Sanitize(text));
        var day = DateOnly.FromDateTime(when.LocalDateTime);
        var plain = Encoding.UTF8.GetBytes(line);
        if (plain.Length + NonceSize + TagSize > MaxRecord) plain = plain[..(MaxRecord - NonceSize - TagSize - 8)];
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
            if (length < NonceSize + TagSize || length > MaxRecord || at + 4 + length > all.Length) yield break;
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
