// Manages the per-user Windows sign-in (Run key) registration for starting myDot, plus the saved preference in data\startup-settings.json.
using Microsoft.Win32;
using System.Text.Json;

namespace MyDot;

/// <summary>Reads and applies the start-at-sign-in setting.</summary>
internal static class StartupRegistration
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    /// <summary>The saved preference; true by default and when the settings file is missing or unreadable.</summary>
    public static bool Preferred(string root)
    {
        var path = Path.Combine(root, "data", "startup-settings.json");
        // Default on; only an explicit saved opt-out disables it.
        try
        {
            if (!File.Exists(path)) return true;
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            return json.RootElement.GetProperty("enabled").GetBoolean();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return true; }
    }
    // Cortana's command (and so its registry entry) is exactly the 0.15.7 string; another edition adds --edition and uses its own value name.
    public static string Command(string root) =>
        $"\"{Path.Combine(root, "app", "myDot.exe")}\" --root \"{root}\" --startup" + (Edition.Current.IsDefault ? "" : $" --edition {Edition.Current.Id}");
    private static string ValueName => Edition.Current.StartupRegistryValue;
    /// <summary>True when the current user's Run entry exists and equals the expected command.</summary>
    public static bool Registered(string root)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return string.Equals(key?.GetValue(ValueName) as string, Command(root), StringComparison.OrdinalIgnoreCase);
    }
    /// <summary>Adds or removes the Run entry and saves the preference. Enabling throws if the published executable is missing or Windows did not keep the entry.</summary>
    public static void Apply(string root, bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
        if (enabled)
        {
            if (!File.Exists(Path.Combine(root, "app", "myDot.exe"))) throw new FileNotFoundException("Published myDot executable is missing.");
            key.SetValue(ValueName, Command(root), RegistryValueKind.String);
            if (!Registered(root)) throw new IOException("Windows did not retain the myDot sign-in registration.");
        }
        else if (Registered(root)) key.DeleteValue(ValueName, throwOnMissingValue: false);
        ConversationStore.Save(Path.Combine(root, "data", "startup-settings.json"), new { enabled });
    }
}
