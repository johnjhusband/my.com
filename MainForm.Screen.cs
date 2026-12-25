using System.Text.Json;

namespace MyDot;

// Backlog B2: the supervisor's screen_windows / screen_look tools land here. The app captures and redacts; the runtime only ever sees the redacted file.
internal sealed partial class MainForm
{
    /// <summary>Handles a screen request message (action "windows" or "look") on a background task and replies through <c>SendVoiceResponseAsync</c> with a result or an error message.</summary>
    private void HandleScreenRequest(JsonElement message)
    {
        var id = message.GetProperty("id").GetString()!;
        var action = message.GetProperty("action").GetString();
        var args = message.TryGetProperty("args", out var a) ? a : default;
        string? Str(string name) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var scope = Str("scope") ?? "screen";
        var window = Str("window");
        _ = Task.Run(async () =>
        {
            object? result = null; string? error = null;
            try
            {
                if (action == "windows") result = ScreenLook.ListWindows(root);
                else if (action == "look")
                {
                    if (scope is not ("screen" or "window")) throw new ArgumentException("scope must be \"screen\" or \"window\".");
                    var r = ScreenLook.Run(root, scope, window);
                    GateScreenshot(r);
                    result = new { path = r.Path, name = r.Name, width = r.Width, height = r.Height, kind = r.Kind, target = r.Target, redacted = r.Redacted, blocked = r.Blocked, detectors = r.Detectors, note = r.Note };
                }
                else throw new ArgumentException("Unknown screen action.");
            }
            catch (Exception e) { error = e.Message; }
            await SendVoiceResponseAsync(id, result, error);
        });
    }
}
