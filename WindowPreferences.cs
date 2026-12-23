using System.Text.Json;

namespace MyDot;

internal sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

internal static class WindowPreferences
{
    private static string SettingsPath(string root) => Path.Combine(root, "data", "window-settings.json");

    internal static WindowPlacement? Load(string root)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(SettingsPath(root)));
            return saved is { Width: >= 400 and <= 20000, Height: >= 300 and <= 20000 } ? saved : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void Apply(Form form, string root)
    {
        var saved = Load(root);
        if (saved == null) return;
        var bounds = new Rectangle(saved.X, saved.Y, saved.Width, saved.Height);
        var work = Screen.FromRectangle(bounds).WorkingArea;
        var width = Math.Clamp(saved.Width, Math.Min(form.MinimumSize.Width, work.Width), work.Width);
        var height = Math.Clamp(saved.Height, Math.Min(form.MinimumSize.Height, work.Height), work.Height);
        form.StartPosition = FormStartPosition.Manual;
        form.Bounds = new Rectangle(Math.Clamp(saved.X, work.Left, work.Right - width),
            Math.Clamp(saved.Y, work.Top, work.Bottom - height), width, height);
        if (saved.Maximized) form.WindowState = FormWindowState.Maximized;
    }

    internal static void Save(string root, Form form, FormWindowState restoreState)
    {
        var bounds = form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds;
        if (bounds.Width < 400 || bounds.Height < 300) return;
        var saved = new WindowPlacement(bounds.X, bounds.Y, bounds.Width, bounds.Height,
            form.WindowState == FormWindowState.Maximized ||
            form.WindowState == FormWindowState.Minimized && restoreState == FormWindowState.Maximized);
        try
        {
            var path = SettingsPath(root);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(saved));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Reveal(Form form, FormWindowState restoreState)
    {
        if (!form.Visible) form.Show();
        if (form.WindowState == FormWindowState.Minimized)
            form.WindowState = restoreState == FormWindowState.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        form.Activate();
    }
}
