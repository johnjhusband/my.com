// Self-tests for screen redaction: patterns, blocklist, detectors, OCR fixture and a local test window.

using System.Drawing;
using System.Drawing.Text;
using System.Windows.Forms;

namespace MyDot;

// Backlog B2 self-tests: pure logic, a GDI-rendered fixture image and one local test window. No model, no audio, no network.
/// <summary>Self-tests for screen redaction: patterns, window blocklist, detectors, an OCR fixture image and a password-field test window.</summary>
internal static class ScreenSelfTests
{
    public static void Run(string testRoot, List<string> tests)
    {
        CheckPatterns(tests);
        CheckBlocklist(tests);
        CheckDetectorsAndSeam(tests);
        CheckOcrFixture(testRoot, tests);
        CheckPasswordWindow(testRoot, tests);
    }

    private static void Expect(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static bool Hits(string text, string category) => SecretPatterns.Find(text).Any(s => s.Category == category);

    private static void CheckPatterns(List<string> tests)
    {
        string[] positives =
        [
            "contact jane.doe@example.com today", "card 4111 1111 1111 1111 on file", "token ghp_abcdefghijklmnopqrstuvwxyz0123456789",
            "AKIAIOSFODNN7EXAMPLE", "password: hunter2hunter", "-----BEGIN RSA PRIVATE KEY-----",
            "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVPmB92K27uhbUJU1p1r_wW1gFWFOEjXk",
            "ssn 123-45-6789", "key sk-abcdefghijklmnopqrstuvwx"
        ];
        foreach (var p in positives) Expect(SecretPatterns.Find(p).Count > 0, "Secret shape not detected: " + p);
        string[] negatives =
        [
            "The quick brown fox jumps over the lazy dog", "version 1.2.3 build 4567", "Order 12345 shipped", "Save the file and close the window.",
            "Meeting at 3 pm in room 204"
        ];
        foreach (var n in negatives) Expect(SecretPatterns.Find(n).Count == 0, "False positive: " + n);
        Expect(SecretPatterns.Luhn("4111111111111111") && !SecretPatterns.Luhn("4111111111111112"), "Luhn check wrong.");
        Expect(SecretPatterns.Entropy("aaaaaaaa") < SecretPatterns.Entropy("a8Fk2Qz9Lm3X"), "Entropy ordering wrong.");
        tests.Add("Screen redaction patterns (B2): emails, Luhn-valid cards, key prefixes, JWT, private-key header, SSN and 'password:' values detected; plain prose and version strings are not; Luhn rejects a bad card number.");
    }

    private static void CheckBlocklist(List<string> tests)
    {
        Expect(WindowBlocklist.Reason("KeePass", "Database") != null && WindowBlocklist.Reason("keepass.exe", "x") != null, "Process blocklist must match the exe name.");
        Expect(WindowBlocklist.Reason("msedge", "Sign in to your account - Microsoft Edge") != null, "Sign-in titles must be blocked.");
        Expect(WindowBlocklist.Reason("msedge", "Docs - InPrivate") != null, "InPrivate must be blocked.");
        Expect(WindowBlocklist.Reason("notepad", "notes.txt - Notepad") == null, "Ordinary window must not be blocked.");
        Expect(WindowBlocklist.Reason("notepad", "notes.txt", ["secret-project"]) == null && WindowBlocklist.Reason("notepad", "secret-project plan", ["secret-project"]) == "user-list", "User blocklist entries must apply.");
        tests.Add("Screen window blocklist (B2): password managers, credential/remote apps, sign-in and private-browsing titles and the optional user list block a window; ordinary windows do not.");
    }

    private sealed class FixedDetector(Rectangle box) : IRegionDetector
    {
        public string Name => "fixed-test";
        public IReadOnlyList<RedactionRegion> Detect(Bitmap image, IReadOnlyList<OcrLine> lines) => [new RedactionRegion(box, "model")];
    }

    private static void CheckDetectorsAndSeam(List<string> tests)
    {
        using var bmp = new Bitmap(200, 100);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.White);
        var line = new OcrLine("pay jane@example.com now", [new OcrWord("pay", new Rectangle(10, 10, 30, 14)), new OcrWord("jane@example.com", new Rectangle(50, 10, 100, 14)), new OcrWord("now", new Rectangle(160, 10, 30, 14))]);
        var regions = new PatternDetector().Detect(bmp, [line]);
        Expect(regions.Count == 1 && regions[0].Box.Contains(new Point(100, 17)) && !regions[0].Box.Contains(new Point(20, 17)), "Only the email word box may be selected.");
        var model = new FixedDetector(new Rectangle(0, 50, 200, 20)).Detect(bmp, []);
        ImageRedactor.Paint(bmp, regions.Concat(model));
        Expect(bmp.GetPixel(100, 17).ToArgb() == Color.Black.ToArgb() && bmp.GetPixel(100, 60).ToArgb() == Color.Black.ToArgb(), "Selected and seam-detected regions must be black.");
        Expect(bmp.GetPixel(20, 17).ToArgb() == Color.White.ToArgb() && bmp.GetPixel(5, 90).ToArgb() == Color.White.ToArgb(), "Pixels outside regions must be untouched.");
        tests.Add("Screen redaction (B2): the pattern detector selects only the matching word boxes, painting blacks them out and leaves other pixels alone, and a fake IRegionDetector (the B3 local-model seam) is painted the same way.");
    }

    private static Bitmap RenderText(params (string text, int y)[] rows)
    {
        var bmp = new Bitmap(900, 160 + rows.Length * 70);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        using var font = new Font("Segoe UI", 28);
        foreach (var (text, y) in rows) g.DrawString(text, font, Brushes.Black, 20, y);
        return bmp;
    }

    private static bool AnyDark(Bitmap b, Rectangle r)
    {
        for (var x = Math.Max(r.Left, 0); x < Math.Min(r.Right, b.Width); x += 2)
            for (var y = Math.Max(r.Top, 0); y < Math.Min(r.Bottom, b.Height); y += 2)
                if (b.GetPixel(x, y).R < 128) return true;
        return false;
    }

    private static void CheckOcrFixture(string testRoot, List<string> tests)
    {
        if (!ScreenOcr.Available()) { tests.Add("Screen OCR fixture (B2): SKIPPED, no Windows OCR language is installed (the feature still sends there, with a note that the OCR check did not run)."); return; }
        using var bmp = RenderText(("Hello wonderful world", 10), ("jane.doe@example.com", 80), ("Pay 4242 4242 4242 4242 now", 150));
        var lines = ScreenOcr.Read(bmp);
        var regions = new PatternDetector().Detect(bmp, lines);
        var seen = string.Join(" | ", lines.Select(l => l.Text));
        Expect(regions.Any(r => r.Category == "email") && regions.Any(r => r.Category == "card-number"), "OCR + patterns must find the email and the card number. OCR read: " + seen);
        ImageRedactor.Paint(bmp, regions);
        Expect(AnyDark(bmp, new Rectangle(20, 10, 400, 50)), "The plain sentence must keep its text.");
        foreach (var r in regions.Where(r => r.Category is "email" or "card-number"))
            Expect(bmp.GetPixel(r.Box.X + r.Box.Width / 2, r.Box.Y + r.Box.Height / 2).ToArgb() == Color.Black.ToArgb(), "A matched word must be black.");
        Expect(!regions.Any(r => r.Box.IntersectsWith(new Rectangle(20, 10, 400, 40))), "The plain sentence must not be selected.");        _ = testRoot;
        tests.Add("Screen OCR fixture (B2, real Windows.Media.Ocr on a GDI-rendered image): an email and a Luhn-valid card number are found and blacked out, the plain sentence is left untouched.");
    }

    private static void CheckPasswordWindow(string testRoot, List<string> tests)
    {
        using var form = new Form { Text = "myDot redaction test window", StartPosition = FormStartPosition.Manual, Location = new Point(40, 40), Size = new Size(420, 220), ShowInTaskbar = false };
        var visible = new TextBox { Left = 20, Top = 20, Width = 300, Text = "visible-text" };
        var secret = new TextBox { Left = 20, Top = 70, Width = 300, UseSystemPasswordChar = true, Text = "hunter2-hunter2" };
        form.Controls.AddRange([visible, secret]);
        form.Show();
        Pump(form, 400);
        try
        {
            var task = Task.Run(() => ScreenPasswords.Find([form.Handle]));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(10); }
            Expect(task.IsCompleted, "UIA password search did not finish.");
            var found = task.Result;
            Expect(found.Any(r => r.IntersectsWith(secret.RectangleToScreen(secret.ClientRectangle))), "UIA must report the password field rectangle.");
            Expect(!found.Any(r => r.IntersectsWith(visible.RectangleToScreen(visible.ClientRectangle))), "The ordinary text box must not be reported.");
            using var shot = ScreenCapture.Window(form.Handle, out var origin);
            Expect(shot.Width > 100 && shot.Height > 100, "Window capture returned an empty image.");
            var rect = found.First(r => r.IntersectsWith(secret.RectangleToScreen(secret.ClientRectangle)));
            ImageRedactor.Paint(shot, [new RedactionRegion(new Rectangle(rect.X - origin.X, rect.Y - origin.Y, rect.Width, rect.Height), "password-field")]);
            Expect(shot.GetPixel(rect.X - origin.X + rect.Width / 2, rect.Y - origin.Y + rect.Height / 2).ToArgb() == Color.Black.ToArgb(), "The password field must be black in the captured window.");

            var dir = Path.Combine(testRoot, "data", "screen-run");
            try
            {
                var look = Task.Run(() => ScreenLook.Run(dir, "window", "redaction test window"));
                var until = DateTime.UtcNow.AddSeconds(40);
                while (!look.IsCompleted && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
                Expect(look.IsCompleted, "ScreenLook.Run did not finish.");
                var run = look.Result;
                Expect(run.Kind == "window" && run.Path.StartsWith(ScreenLook.ScreensDir(dir)) && File.Exists(run.Path), "A window look must write one redacted image inside the inbox.");
                Expect(run.Redacted.GetValueOrDefault("password-field") >= 1, "The look must have blacked out the password field.");
                Expect(Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length == 1, "Only the redacted image may be written.");

                // OCR unavailable: still sent, password boxes still blacked out, and the note says the OCR check did not run.
                var noOcr = Task.Run(() => ScreenLook.Run(dir, "window", "redaction test window", null, _ => throw new InvalidOperationException("no OCR language")));
                until = DateTime.UtcNow.AddSeconds(40);
                while (!noOcr.IsCompleted && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
                Expect(noOcr.IsCompletedSuccessfully && File.Exists(noOcr.Result.Path), "A look must not be refused when OCR cannot run.");
                Expect(noOcr.Result.Note.Contains("did NOT run") && noOcr.Result.Redacted.GetValueOrDefault("password-field") >= 1, "Without OCR the note must say so and password fields must still be blacked out.");

                // A blocklisted window is captured and sent, blacked out whole.
                Directory.CreateDirectory(Path.Combine(dir, "data"));
                File.WriteAllText(Path.Combine(dir, "data", "screen-blocklist.json"), "{\"block\":[\"redaction test window\"]}");
                var blockedLook = Task.Run(() => ScreenLook.Run(dir, "window", "redaction test window", null, _ => []));
                until = DateTime.UtcNow.AddSeconds(40);
                while (!blockedLook.IsCompleted && DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
                Expect(blockedLook.IsCompletedSuccessfully && File.Exists(blockedLook.Result.Path), "A blocklisted window must still produce an image.");
                Expect(blockedLook.Result.Blocked.Length == 1 && blockedLook.Result.Redacted.GetValueOrDefault("blocked-window") == 1, "A blocklisted window must be reported and blacked out.");
                using (var img = new Bitmap(blockedLook.Result.Path))
                    Expect(img.GetPixel(img.Width / 2, img.Height / 2).ToArgb() == Color.Black.ToArgb() && img.GetPixel(30, img.Height / 2).ToArgb() == Color.Black.ToArgb(), "A blocklisted window must be entirely black.");
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }
        finally { form.Close(); }
        tests.Add("Screen password detection (B2, local test window): UI Automation IsPassword finds the password text box and not the ordinary one, PrintWindow captures the window, the field is blacked out, ScreenLook.Run (window scope) writes a redacted image inside the inbox, still sends when OCR cannot run (with a note), and blacks out a blocklisted window whole instead of refusing.");
    }
    private static void Pump(Form form, int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
    }
}
