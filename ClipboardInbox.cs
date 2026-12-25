using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace MyDot;

/// <summary>A pasted attachment: where it is stored, its kind ("image", "file", "other" or "folder-reference"), size in bytes, and whether it is only referenced by path.</summary>
internal sealed record PasteItem(string Path, string Kind, string Name, long Size, string Description, bool Reference = false);

// Saves clipboard payloads that cannot live in the text box under data\inbox\<timestamp>\.
/// <summary>Captures non-text-box clipboard content (files, images, long text, raw formats) into the inbox folder, enforcing count and size limits.</summary>
internal static class ClipboardInbox
{
    /// <summary>Maximum attachments per message.</summary>
    public const int MaxCount = 10;
    /// <summary>Per-item size limits and the total limit, in bytes.</summary>
    public const long ImageLimit = 10 * 1024 * 1024, FileLimit = 50 * 1024 * 1024, OtherLimit = 10 * 1024 * 1024, TotalLimit = 100 * 1024 * 1024;
    /// <summary>Pasted text longer than this many characters is saved as a file instead of inserted.</summary>
    public const int TextAsFileThreshold = 20000;
    private static readonly HashSet<string> synthesized = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bitmap", "System.Drawing.Bitmap", "EnhancedMetafile", "MetaFilePict", "Palette", "FileGroupDescriptor", "FileGroupDescriptorW",
        "FileContents", "Locale", "OEMText", "UnicodeText", "Text", "System.String", "CSV", "Dib", "DibV5", "Shell IDList Array", "Preferred DropEffect"
    };

    /// <summary>Outcome of a capture: text to insert (if any), saved attachments, and user-facing notes about anything skipped or failed.</summary>
    public sealed record Result(string? Text, List<PasteItem> Items, List<string> Notes);

    /// <summary>Plain-language description of how the attachment is made available to the model.</summary>
    public static string Describe(PasteItem item) => item.Kind switch
    {
        "image" when item.Size <= 5 * 1024 * 1024 && System.IO.Path.GetExtension(item.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" => "sent to the model as an image, and stored by path",
        "image" => "stored by path (too large or unsupported format to send to the model directly)",
        "folder-reference" => "folder referenced by path (not copied)",
        _ when IsTextName(item.Name) => "text: supervisor reads it with read_file; workers read it by path",
        _ => "stored by path only: the model cannot read this format; a worker must open it"
    };

    private static bool IsTextName(string name) => System.IO.Path.GetExtension(name).ToLowerInvariant() is ".txt" or ".md" or ".csv" or ".json" or ".xml" or ".html" or ".htm" or ".rtf" or ".log" or ".tsv";

    // True when the default text-box paste is the right behavior (short plain text, no files).
    public static bool IsPlainTextPaste()
    {
        try
        {
            if (Clipboard.ContainsFileDropList() || !Clipboard.ContainsText()) return false;
            return Clipboard.GetText().Length <= TextAsFileThreshold;
        }
        catch (ExternalException) { return false; }
    }

    /// <summary>Formats a byte count as B, KB or MB.</summary>
    public static string Format(long bytes) => bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} MB" : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} B";

    /// <summary>Reads the clipboard (retrying if busy) and saves files, long text, images or raw formats under data\inbox\&lt;timestamp&gt;, subject to the limits; folders are referenced, not copied. Must run on the UI thread.</summary>
    /// <param name="existing">Attachments already on the message, counted toward the limits.</param>
    public static Result Capture(string root, IReadOnlyList<PasteItem> existing)
    {
        var items = new List<PasteItem>();
        var notes = new List<string>();
        string? text = null;
        IDataObject? data = null;
        for (var attempt = 0; attempt < 5 && data == null; attempt++)
        {
            try { data = Clipboard.GetDataObject(); }
            catch (ExternalException) { Thread.Sleep(50); }
        }
        if (data == null) return new(null, items, new() { "The clipboard is in use by another program. Try again." });
        var dir = Path.Combine(root, "data", "inbox", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        long total = existing.Sum(i => i.Size);

        bool Room(long size, long limit, string name)
        {
            if (existing.Count + items.Count >= MaxCount) { notes.Add($"Not attached: {name}. At most {MaxCount} attachments per message."); return false; }
            if (size > limit) { notes.Add($"Not attached: {name} is {Format(size)}; the limit for this type is {Format(limit)}."); return false; }
            if (total + size > TotalLimit) { notes.Add($"Not attached: {name}. Attachments may total at most {Format(TotalLimit)}."); return false; }
            return true;
        }
        PasteItem Save(string name, byte[] bytes, string kind, string description)
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Safe(name));
            File.WriteAllBytes(path, bytes);
            total += bytes.Length;
            return new(path, kind, Path.GetFileName(path), bytes.Length, description);
        }

        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                foreach (var source in paths)
                {
                    if (Directory.Exists(source))
                    {
                        if (existing.Count + items.Count >= MaxCount) { notes.Add($"Not attached: {source}. At most {MaxCount} attachments per message."); continue; }
                        items.Add(new(source, "folder-reference", Path.GetFileName(source.TrimEnd('\\')), 0, "Folder pasted from the clipboard; referenced by path, not copied.", true));
                    }
                    else if (File.Exists(source))
                    {
                        var info = new FileInfo(source);
                        if (!Room(info.Length, FileLimit, info.Name)) continue;
                        Directory.CreateDirectory(dir);
                        var destination = Path.Combine(dir, Safe(info.Name));
                        File.Copy(source, destination, overwrite: false);
                        total += info.Length;
                        items.Add(new(destination, "file", info.Name, info.Length, $"File pasted from the clipboard (original: {source})."));
                    }
                }
            }
            else if (data.GetDataPresent(DataFormats.UnicodeText) || data.GetDataPresent(DataFormats.Text))
            {
                var value = (data.GetData(DataFormats.UnicodeText) ?? data.GetData(DataFormats.Text)) as string ?? "";
                if (value.Length > TextAsFileThreshold)
                {
                    var bytes = new UTF8Encoding(false).GetBytes(value);
                    if (Room(bytes.Length, FileLimit, "pasted text.txt")) items.Add(Save("pasted text.txt", bytes, "file", $"Long text pasted from the clipboard ({value.Length} characters)."));
                }
                else text = value;
            }
            else if (ExtractImage(data) is { } picture)
            {
                var imageName = $"pasted image{picture.Extension}";
                if (Room(picture.Bytes.Length, ImageLimit, imageName))
                    items.Add(Save(imageName, picture.Bytes, "image", $"Image/screenshot pasted from the clipboard ({picture.Source}){picture.SizeText}."));
            }
            else
            {
                var saved = false;
                foreach (var (format, extension) in new[] { (DataFormats.Rtf, ".rtf"), (DataFormats.Html, ".html") })
                {
                    if (!data.GetDataPresent(format) || data.GetData(format) is not string rich) continue;
                    var bytes = new UTF8Encoding(false).GetBytes(rich);
                    if (Room(bytes.Length, OtherLimit, $"clipboard{extension}")) { items.Add(Save($"clipboard{extension}", bytes, "file", $"Rich text ({format}) pasted from the clipboard.")); saved = true; }
                }
                if (!saved)
                {
                    foreach (var format in data.GetFormats(false).Where(f => !synthesized.Contains(f) && !IsMetadataFormat(f)))
                    {
                        var bytes = FormatBytes(data, format);
                        if (bytes == null || bytes.Length <= 8) continue;
                        if (Room(bytes.Length, OtherLimit, $"{format} data")) items.Add(Save($"clipboard {format}.bin", bytes, "other", $"Raw clipboard data in format '{format}'."));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ExternalException or InvalidOperationException)
        {
            notes.Add($"Paste failed: {e.Message}");
        }
        if (text == null && items.Count == 0 && notes.Count == 0) notes.Add("The clipboard is empty or holds data myDot cannot save.");
        return new(text, items, notes);
    }

    /// <summary>An image extracted from the clipboard: bytes, file extension, a source description and optional dimension text.</summary>
    public sealed record Picture(byte[] Bytes, string Extension, string Source, string SizeText);

    private static readonly System.Text.RegularExpressions.Regex metadataFormat = new(
        @"^(Can(Upload|Include)|Exclude|Clipboard ?Viewer|Ole ?Private|Drag|Paste ?Succeeded|Performed|Shell |Is[A-Z]|Disable|Async|InShell|Untrusted|Object ?Descriptor|Link ?Source|Embed ?Source|Own(er)?Link|Object ?Link|Native$|DataObject$|Computed|Drop ?Description|Format\d+$)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Windows adds many flag-style formats (cloud/history eligibility, drag state...) that carry no user content.
    public static bool IsMetadataFormat(string format) => metadataFormat.IsMatch(format);

    // Identifies real image bytes by file signature, never by clipboard format name or extension.
    public static string? SniffImageExtension(byte[] b)
    {
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A) return ".png";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8' && (b[4] == '7' || b[4] == '9') && b[5] == 'a') return ".gif";
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return ".webp";
        if (b.Length >= 26 && b[0] == 'B' && b[1] == 'M' && BitConverter.ToUInt32(b, 14) is 12 or 40 or 52 or 56 or 108 or 124) return ".bmp";
        return null;
    }

    // Wraps a clipboard DIB (BITMAPINFOHEADER + pixels) in a BMP file header so it can be decoded.
    public static byte[]? DibToBmp(byte[] dib)
    {
        if (dib.Length < 40) return null;
        var headerSize = BitConverter.ToUInt32(dib, 0);
        if (headerSize is not (40 or 52 or 56 or 108 or 124)) return null;
        var bitCount = BitConverter.ToUInt16(dib, 14);
        var compression = BitConverter.ToUInt32(dib, 16);
        var colors = BitConverter.ToUInt32(dib, 32);
        if (colors == 0 && bitCount <= 8) colors = 1u << bitCount;
        var masks = headerSize == 40 && compression == 3 ? 12u : 0u;
        var offset = 14 + headerSize + masks + colors * 4;
        if (offset > 14 + dib.Length) return null;
        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.GetBytes((uint)bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(offset).CopyTo(bmp, 10);
        dib.CopyTo(bmp, 14);
        return bmp;
    }

    /// <summary>Re-encodes image bytes as PNG; returns null if they cannot be decoded.</summary>
    public static byte[]? ToPng(byte[] encoded)
    {
        try
        {
            using var input = new MemoryStream(encoded);
            using var image = Image.FromStream(input);
            return ToPng(image);
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException) { return null; }
    }

    private static byte[] ToPng(Image image)
    {
        using var copy = new Bitmap(image);
        using var output = new MemoryStream();
        copy.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    private static byte[]? FormatBytes(IDataObject data, string format)
    {
        try
        {
            return data.GetData(format) switch
            {
                MemoryStream ms => ms.ToArray(),
                Stream s => ReadAll(s),
                byte[] raw => raw,
                string text => new UTF8Encoding(false).GetBytes(text),
                _ => null
            };
        }
        catch (Exception e) when (e is IOException or ExternalException or InvalidOperationException or NotSupportedException) { return null; }
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static string Dimensions(byte[] png)
    {
        try { using var s = new MemoryStream(png); using var i = Image.FromStream(s, false, false); return $", {i.Width}x{i.Height} px"; }
        catch (Exception) { return ""; }
    }

    // Finds a real image on the clipboard: registered PNG/JPEG/GIF/WebP bytes, a bitmap, a DIB (converted to PNG), or any format whose bytes carry an image signature.
    public static Picture? ExtractImage(IDataObject data)
    {
        Picture? Make(byte[] bytes, string source)
        {
            var extension = SniffImageExtension(bytes);
            if (extension == null) return null;
            if (extension == ".bmp") { bytes = ToPng(bytes) ?? bytes; extension = SniffImageExtension(bytes) ?? ".bmp"; source += " converted to PNG"; }
            return new(bytes, extension, source, extension == ".png" ? Dimensions(bytes) : "");
        }

        foreach (var format in new[] { "PNG", "image/png", "JFIF", "image/jpeg", "GIF", "image/gif", "image/webp" })
            if (data.GetDataPresent(format) && FormatBytes(data, format) is { } raw && Make(raw, $"{format} format") is { } found) return found;
        try
        {
            if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is Image image)
            {
                var png = ToPng(image);
                return new(png, ".png", "bitmap", Dimensions(png));
            }
        }
        catch (Exception e) when (e is ExternalException or ArgumentException or InvalidOperationException) { /* try the raw DIB below */ }
        foreach (var format in new[] { DataFormats.Dib, "Format17" })
        {
            if (!data.GetDataPresent(format) || FormatBytes(data, format) is not { } dib) continue;
            if (DibToBmp(dib) is { } bmp && ToPng(bmp) is { } converted) return new(converted, ".png", "DIB converted to PNG", Dimensions(converted));
        }
        foreach (var format in data.GetFormats(false))
            if (!IsMetadataFormat(format) && FormatBytes(data, format) is { Length: > 8 } bytes && Make(bytes, $"{format} format") is { } sniffed) return sniffed;
        return null;
    }

    private static string Safe(string name)
    {
        var cleaned = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "clipboard.bin" : cleaned.Length > 120 ? cleaned[^120..] : cleaned;
    }
}
