using System.Text.Json;

namespace MyDot;

// The GitHub login Copilot authentication is pinned to (data\copilot-auth.json, never a token).
internal static class CopilotAuthSettings
{
    internal const string DefaultLogin = "jhusband_microsoft";
    private static string PathFor(string root) => Path.Combine(root, "data", "copilot-auth.json");

    internal static bool ValidLogin(string? login) =>
        !string.IsNullOrEmpty(login) && login.Length <= 39 && char.IsAsciiLetterOrDigit(login[0]) &&
        login.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static string Load(string root)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            var value = doc.RootElement.TryGetProperty("pinnedLogin", out var p) ? p.GetString()?.Trim() : null;
            return ValidLogin(value) ? value! : DefaultLogin;
        }
        catch { return DefaultLogin; }
    }

    internal static void Save(string root, string login)
    {
        if (!ValidLogin(login)) throw new ArgumentException("Enter a GitHub user name (letters, digits, - and _).");
        ConversationStore.Save(PathFor(root), new { pinnedLogin = login });
    }

    // Plain status from the runtime's "auth" event; contains no secrets.
    internal sealed record Status(string Login, bool Ok, string Code, string Message);
    internal static Status? Parse(JsonElement e) =>
        e.TryGetProperty("pinnedLogin", out var login) && e.TryGetProperty("ok", out var ok)
            ? new Status(login.GetString() ?? "", ok.GetBoolean(), e.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "", e.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "")
            : null;
}
