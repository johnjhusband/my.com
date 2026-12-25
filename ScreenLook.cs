// Screen capture, local OCR and password-field discovery, plus the ScreenLook pipeline that captures, redacts and saves a screenshot.
// Only the redacted image is written to disk (under data\inbox\screens).
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace MyDot;

/// <summary>A visible top-level window: handle, title, process name, process id and frame bounds in virtual-screen coordinates.</summary>
internal sealed record WindowInfo(IntPtr Handle, string Title, string Process, int Pid, Rectangle Bounds);

// Window enumeration and capture. Captures stay in memory; only the redacted result is ever written to disk.
/// <summary>Enumerates windows and captures them in memory.</summary>
internal static class ScreenCapture
{
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT value, int size);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>Lists visible, non-minimized, non-cloaked, titled windows of at least 40x30 pixels, topmost first.</summary>
    public static List<WindowInfo> Windows()
    {
        var list = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            if (DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            var sb = new StringBuilder(256); GetWindowText(h, sb, 256);
            var title = sb.ToString();
            if (title.Length == 0) return true;
            var bounds = FrameBounds(h);
            if (bounds.Width < 40 || bounds.Height < 30) return true;
            GetWindowThreadProcessId(h, out var pid);
            string name; try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; } catch { name = ""; }
            list.Add(new WindowInfo(h, title, name, (int)pid, bounds));
            return true;
        }, IntPtr.Zero);
        return list; // EnumWindows order is top of the z-order first
    }

    /// <summary>Window bounds from the DWM extended frame (excluding the drop shadow), falling back to GetWindowRect.</summary>
    public static Rectangle FrameBounds(IntPtr h)
    {
        if (DwmGetWindowAttribute(h, 9, out RECT r, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(h, out r);
        return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
    }

    /// <summary>Bounds of the combined area of all monitors.</summary>
    public static Rectangle VirtualScreen => SystemInformation.VirtualScreen;

    /// <summary>Captures all monitors into an in-memory bitmap.</summary>
    public static Bitmap Screen()
    {
        var v = VirtualScreen;
        var bmp = new Bitmap(v.Width, v.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(v.Left, v.Top, 0, 0, v.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    // The capture covers GetWindowRect; the returned origin is that rectangle's top-left in screen coordinates.
    /// <summary>Captures one window with PrintWindow; throws InvalidOperationException if Windows cannot draw it.</summary>
    public static Bitmap Window(IntPtr h, out Point origin)
    {
        GetWindowRect(h, out var r);
        origin = new Point(r.Left, r.Top);
        var bmp = new Bitmap(Math.Max(1, r.Right - r.Left), Math.Max(1, r.Bottom - r.Top), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        var hdc = g.GetHdc();
        try { if (!PrintWindow(h, hdc, 2)) throw new InvalidOperationException("Windows would not draw that window (PrintWindow failed)."); }
        finally { g.ReleaseHdc(hdc); }
        return bmp;
    }
}

// Windows.Media.Ocr: offline, built in, installed languages only.
/// <summary>Offline text recognition using the built-in Windows OCR engine.</summary>
internal static class ScreenOcr
{
    /// <summary>True when Windows OCR has at least one usable user-profile language.</summary>
    public static bool Available() { try { return OcrEngine.TryCreateFromUserProfileLanguages() != null; } catch { return false; } }

    /// <summary>Runs OCR over the image in overlapping tiles (at most 4000 px, 80 px overlap) and returns lines with word boxes in image coordinates. Blocks synchronously; throws if no OCR language is installed.</summary>
    public static List<OcrLine> Read(Bitmap image)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? throw new InvalidOperationException("Windows OCR has no language installed");
        var lines = new List<OcrLine>();
        var max = (int)Math.Min(OcrEngine.MaxImageDimension, 4000);
        const int overlap = 80;
        for (var y = 0; y < image.Height; y += max - overlap)
            for (var x = 0; x < image.Width; x += max - overlap)
            {
                var tile = new Rectangle(x, y, Math.Min(max, image.Width - x), Math.Min(max, image.Height - y));
                if (tile.Width < 8 || tile.Height < 8) continue;
                using var piece = image.Clone(tile, PixelFormat.Format32bppArgb);
                foreach (var line in ReadTile(engine, piece))
                    lines.Add(new OcrLine(line.Text, line.Words.Select(w => new OcrWord(w.Text, new Rectangle(w.Box.X + x, w.Box.Y + y, w.Box.Width, w.Box.Height))).ToList()));
                if (x + max >= image.Width) break;
            }
        return lines;
    }

    private static List<OcrLine> ReadTile(OcrEngine engine, Bitmap tile)
    {
        using var ms = new MemoryStream();
        tile.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        using var stream = ms.AsRandomAccessStream();
        var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
        using var soft = decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask().GetAwaiter().GetResult();
        var result = engine.RecognizeAsync(soft).AsTask().GetAwaiter().GetResult();
        return result.Lines.Select(l => new OcrLine(l.Text, l.Words.Select(w =>
            new OcrWord(w.Text, new Rectangle((int)w.BoundingRect.X, (int)w.BoundingRect.Y, (int)Math.Ceiling(w.BoundingRect.Width), (int)Math.Ceiling(w.BoundingRect.Height)))).ToList())).ToList();
    }
}

// UI Automation IsPassword: exact rectangles for password boxes, found without reading any pixels.
/// <summary>Locates password fields through UI Automation without reading pixels.</summary>
internal static class ScreenPasswords
{
    /// <summary>Returns screen-coordinate rectangles of password fields in the given windows, querying each window in parallel. Windows that fail or exceed <paramref name="timeoutMs"/> (milliseconds) contribute nothing; blocks the calling thread.</summary>
    public static List<Rectangle> Find(IEnumerable<IntPtr> windows, int timeoutMs = 6000)
    {
        var found = new List<Rectangle>();
        var tasks = windows.Select(h => Task.Run(() =>
        {
            try
            {
                var root = AutomationElement.FromHandle(h);
                var hits = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsPasswordProperty, true));
                var rects = new List<Rectangle>();
                foreach (AutomationElement e in hits)
                {
                    var r = e.Current.BoundingRectangle;
                    if (!r.IsEmpty && !double.IsInfinity(r.Width)) rects.Add(Rectangle.Round(new RectangleF((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height)));
                }
                return rects;
            }
            catch { return new List<Rectangle>(); }
        })).ToArray();
        // Pump-free wait: callers run this off the UI thread, or keep pumping messages themselves while the tasks run.
        Task.WaitAll(tasks, timeoutMs);
        foreach (var t in tasks) if (t.IsCompletedSuccessfully) found.AddRange(t.Result);
        return found;
    }
}

/// <summary>Outcome of a screen look: the saved redacted image (path, name, size), what was captured, redaction counts per category, blocked-window reasons, detectors used and a note on what was and was not checked.</summary>
internal sealed record ScreenLookResult(string Path, string Name, int Width, int Height, string Kind, string Target, Dictionary<string, int> Redacted, string[] Blocked, string[] Detectors, string Note);

/// <summary>Captures a window or all screens, redacts secrets locally and saves the result under data\inbox\screens.</summary>
internal static class ScreenLook
{
    // The local private-information model (PrivacyRegionDetector) is added here while the Settings switch is on.
    public static readonly List<IRegionDetector> ExtraDetectors = new();

    private const long MaxBytes = 4_500_000;
    private const int MaxEdge = 2560;

    /// <summary>Folder where redacted screenshots are saved (the newest 30 files are kept).</summary>
    public static string ScreensDir(string root) => System.IO.Path.Combine(root, "data", "inbox", "screens");

    /// <summary>Reads extra blocked process names or title fragments from data\screen-blocklist.json ("block" array); empty when missing or unreadable.</summary>
    public static string[] UserBlocklist(string root)
    {
        try
        {
            var file = System.IO.Path.Combine(root, "data", "screen-blocklist.json");
            if (!File.Exists(file)) return [];
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("block", out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(e => e.GetString() ?? "").ToArray() : [];
        }
        catch (Exception e) when (e is IOException or JsonException) { return []; }
    }

    /// <summary>Lists visible windows with bounds; titles of blocklisted windows are replaced by a placeholder.</summary>
    public static object ListWindows(string root)
    {
        var extra = UserBlocklist(root);
        var windows = ScreenCapture.Windows().Select(w =>
        {
            var reason = WindowBlocklist.Reason(w.Process, w.Title, extra);
            return new { process = w.Process, title = reason == null ? w.Title : "(blocked window)", blocked = reason != null, x = w.Bounds.X, y = w.Bounds.Y, width = w.Bounds.Width, height = w.Bounds.Height };
        }).ToArray();
        return new { windows };
    }

    // Everything before the final write works on the in-memory capture. The image is always sent: checks that cannot run are reported in the note instead of refusing.
    /// <summary>Captures the window matching <paramref name="windowQuery"/> (title fragment or process name) when <paramref name="scope"/> is "window", otherwise all screens; redacts and saves it. The optional delegates replace the password finder, OCR and extra detectors (for tests).</summary>
    public static ScreenLookResult Run(string root, string scope, string? windowQuery, Func<IEnumerable<IntPtr>, List<Rectangle>>? passwordFinder = null,
        Func<Bitmap, List<OcrLine>>? ocr = null, IEnumerable<IRegionDetector>? detectors = null)
    {
        passwordFinder ??= hs => ScreenPasswords.Find(hs);
        ocr ??= ScreenOcr.Read;
        var extra = UserBlocklist(root);
        var windows = ScreenCapture.Windows();
        var regions = new List<RedactionRegion>();
        var blocked = new List<string>();
        Bitmap bmp; Point origin; string kind, target;

        if (scope == "window")
        {
            var q = (windowQuery ?? "").Trim();
            if (q.Length == 0) throw new ArgumentException("Give window: part of a window title or a process name (see screen_windows).");
            var w = windows.FirstOrDefault(x => x.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || x.Process.Equals(q, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"No visible window matches \"{q}\". Call screen_windows.");
            kind = "window"; target = w.Title;
            bmp = ScreenCapture.Window(w.Handle, out origin);
            // A blocklisted target is still sent, but blacked out whole.
            if (WindowBlocklist.Reason(w.Process, w.Title, extra) is { } reason)
            {
                blocked.Add(reason);
                target = "(blocked window)";
                regions.Add(new RedactionRegion(new Rectangle(0, 0, bmp.Width, bmp.Height), "blocked-window"));
            }
            AddPasswordRegions(regions, passwordFinder, [w.Handle], origin);
            AddBlockedWindows(regions, blocked, windows.Where(x => x.Handle != w.Handle && x.Bounds.IntersectsWith(new Rectangle(origin, bmp.Size))), extra, origin);
        }
        else
        {
            kind = "screen"; target = "all screens";
            bmp = ScreenCapture.Screen(); origin = ScreenCapture.VirtualScreen.Location;
            AddBlockedWindows(regions, blocked, windows, extra, origin);
            AddPasswordRegions(regions, passwordFinder, windows.Where(x => WindowBlocklist.Reason(x.Process, x.Title, extra) == null).Select(x => x.Handle), origin);
        }

        using (bmp)
        {
            // Never refuse: if OCR cannot run, the other checks still apply and the result says so.
            List<OcrLine> lines; string? ocrNote = null;
            try { lines = ocr(bmp); }
            catch (Exception e) { lines = []; ocrNote = "The OCR text check did NOT run (" + e.Message + ") so text secrets such as emails, card numbers and tokens were not looked for; password fields and blocked windows were still blacked out."; }
            foreach (var d in new IRegionDetector[] { new PatternDetector() }.Concat(ExtraDetectors).Concat(detectors ?? []))
                regions.AddRange(d.Detect(bmp, lines));
            ImageRedactor.Paint(bmp, regions);
            return Save(root, bmp, kind, target, ImageRedactor.Counts(regions), blocked, ["patterns", .. ExtraDetectors.Select(d => d.Name)], ocrNote);
        }
    }

    private static void AddPasswordRegions(List<RedactionRegion> regions, Func<IEnumerable<IntPtr>, List<Rectangle>> finder, IEnumerable<IntPtr> handles, Point origin)
    {
        foreach (var r in finder(handles))
            regions.Add(new RedactionRegion(Rectangle.Inflate(new Rectangle(r.X - origin.X, r.Y - origin.Y, r.Width, r.Height), 4, 4), "password-field"));
    }

    private static void AddBlockedWindows(List<RedactionRegion> regions, List<string> blocked, IEnumerable<WindowInfo> windows, string[] extra, Point origin)
    {
        foreach (var x in windows)
            if (WindowBlocklist.Reason(x.Process, x.Title, extra) is { } why)
            {
                blocked.Add(why);
                regions.Add(new RedactionRegion(new Rectangle(x.Bounds.X - origin.X, x.Bounds.Y - origin.Y, x.Bounds.Width, x.Bounds.Height), "blocked-window"));
            }
    }

    private static ScreenLookResult Save(string root, Bitmap image, string kind, string target, Dictionary<string, int> counts,     List<string> blocked, string[] detectors, string? ocrNote = null)
    {
        var dir = ScreensDir(root);
        Directory.CreateDirectory(dir);
        Bitmap? scaled = null;
        try
        {
            var source = image;
            if (Math.Max(image.Width, image.Height) > MaxEdge)
            {
                var f = (double)MaxEdge / Math.Max(image.Width, image.Height);
                scaled = new Bitmap((int)(image.Width * f), (int)(image.Height * f));
                using (var g = Graphics.FromImage(scaled)) { g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; g.DrawImage(image, 0, 0, scaled.Width, scaled.Height); }
                source = scaled;
            }
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            var path = System.IO.Path.Combine(dir, $"{kind}-{stamp}.png");
            source.Save(path, ImageFormat.Png);
            if (new FileInfo(path).Length > MaxBytes)
            {
                File.Delete(path);
                path = System.IO.Path.Combine(dir, $"{kind}-{stamp}.jpg");
                var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
                using var ep = new EncoderParameters(1); ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
                source.Save(path, codec, ep);
            }
            Prune(dir);
            return new ScreenLookResult(path, System.IO.Path.GetFileName(path), source.Width, source.Height, kind, target, counts, blocked.Distinct().ToArray(), detectors,
                (ocrNote != null ? ocrNote + " " : "Checked locally for password fields, blocked windows and known secret shapes (emails, card numbers, tokens, key prefixes, high-entropy strings, 'password:' values) and blacked out. ")
                + "Other private content that those checks cannot recognise is NOT redacted.");
        }
        finally { scaled?.Dispose(); }
    }

    private static void Prune(string dir)
    {
        try { foreach (var f in new DirectoryInfo(dir).GetFiles().OrderByDescending(f => f.CreationTimeUtc).Skip(30)) f.Delete(); }
        catch (IOException) { }
    }
}
