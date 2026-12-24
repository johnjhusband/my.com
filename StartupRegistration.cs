using Microsoft.Win32;
using System.Text.Json;

namespace MyDot;

internal static class StartupRegistration
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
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
        catch { return true; }
    }
    // Cortana's command (and so its registry entry) is exactly the 0.15.7 string; another edition adds --edition and uses its own value name.
    public static string Command(string root) =>
        $"\"{Path.Combine(root, "app", "myDot.exe")}\" --root \"{root}\" --startup" + (Edition.Current.IsDefault ? "" : $" --edition {Edition.Current.Id}");
    private static string ValueName => Edition.Current.StartupRegistryValue;
    public static bool Registered(string root)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return string.Equals(key?.GetValue(ValueName) as string, Command(root), StringComparison.OrdinalIgnoreCase);
    }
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
