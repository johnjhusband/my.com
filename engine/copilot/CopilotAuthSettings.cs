using System.Text.Json;

namespace MyDot;

// The GitHub login Copilot authentication is pinned to (data\copilot-auth.json, never a token).
/// <summary>Loads and saves the pinned GitHub login in data\copilot-auth.json.</summary>
internal static class CopilotAuthSettings
{
    /// <summary>Value returned when no valid login is saved: empty, meaning authentication is not pinned.</summary>
    internal const string DefaultLogin = "";
    private static string PathFor(string root) => Path.Combine(root, "data", "copilot-auth.json");

    /// <summary>True for a plausible GitHub user name: up to 39 characters of letters, digits, '-' or '_', starting with a letter or digit.</summary>
    internal static bool ValidLogin(string? login) =>
        !string.IsNullOrEmpty(login) && login.Length <= 39 && char.IsAsciiLetterOrDigit(login[0]) &&
        login.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Returns the saved pinned login, or <see cref="DefaultLogin"/> (empty, not pinned) when missing, unreadable or invalid.</summary>
    internal static string Load(string root)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathFor(root)));
            var value = doc.RootElement.TryGetProperty("pinnedLogin", out var p) ? p.GetString()?.Trim() : null;
            return ValidLogin(value) ? value! : DefaultLogin;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return DefaultLogin; }
    }

    /// <summary>Saves the pinned login (surrounding whitespace and invisible paste characters removed); throws ArgumentException naming the first rejected character if it is not valid.</summary>
    internal static void Save(string root, string login)
    {
        login = new string(login.Where(c => !char.IsWhiteSpace(c) && c is not ('\u200B' or '\u200C' or '\u200D' or '\uFEFF')).ToArray());
        if (!ValidLogin(login))
        {
            var bad = login.FirstOrDefault(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
            var detail = bad != default ? $" Rejected character: '{bad}' (U+{(int)bad:X4})." : login.Length > 39 ? " It is longer than 39 characters." : "";
            throw new ArgumentException("Enter a GitHub user name (letters, digits, - and _)." + detail);
        }
        ConversationStore.Save(PathFor(root), new { pinnedLogin = login });
    }

    // Plain status from the runtime's "auth" event; contains no secrets.
    /// <summary>Authentication state reported by the runtime: pinned login, success flag, and optional code and message.</summary>
    internal sealed record Status(string Login, bool Ok, string Code, string Message);
    /// <summary>Parses the runtime's auth event; null when the pinnedLogin or ok fields are absent.</summary>
    internal static Status? Parse(JsonElement e) =>
        e.TryGetProperty("pinnedLogin", out var login) && e.TryGetProperty("ok", out var ok)
            ? new Status(login.GetString() ?? "", ok.GetBoolean(), e.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "", e.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "")
            : null;
}
