using System.Text.Json;

namespace MyDot;

// Persists and restores the main window's position, size and maximized state (data/window-settings.json).
/// <summary>Saved window bounds in screen pixels plus whether the window was maximized.</summary>
internal sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

/// <summary>Loads, applies, saves and reveals the main window placement.</summary>
internal static class WindowPreferences
{
    private static string SettingsPath(string root) => Path.Combine(root, "data", "window-settings.json");

    /// <summary>Returns the saved placement, or null if missing, unreadable or outside the sane size range (400x300 to 20000).</summary>
    internal static WindowPlacement? Load(string root)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(SettingsPath(root)));
            return saved is { Width: >= 400 and <= 20000, Height: >= 300 and <= 20000 } ? saved : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Applies the saved placement to the form, clamped to the working area of the screen it was on; no-op without a saved value.</summary>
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

    /// <summary>Writes the placement atomically (temp file then move), using restore bounds when not in the normal state; IO failures are ignored.</summary>
    /// <param name="restoreState">The state to treat as the pre-minimize state, so a minimized window that was maximized is saved as maximized.</param>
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

    /// <summary>Shows, un-minimizes (back to maximized or normal per <paramref name="restoreState"/>) and activates the form.</summary>
    internal static void Reveal(Form form, FormWindowState restoreState)
    {
        if (!form.Visible) form.Show();
        if (form.WindowState == FormWindowState.Minimized)
            form.WindowState = restoreState == FormWindowState.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
        form.Activate();
    }
}
