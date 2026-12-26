// Private-information filter in the window: status line, Settings switch, idle unload and the hold-or-send-as-is gate for everything sent to the engine.

namespace MyDot;

// Backlog B3: a local model removes private information before text, files, transcripts and screenshots go to the off-hardware engine.
// If the model cannot load, crashes or times out, the app says so, holds the message and lets the user send it as it is.
internal sealed partial class MainForm
{
    private readonly PrivacyFilter piiFilter;
    private readonly PrivacyRegionDetector piiDetector;
    private readonly Label privacyStatus = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Tag = "muted", AccessibleName = "Private-information filter status" };
    private readonly System.Windows.Forms.Timer piiIdle = new() { Interval = 60_000 };
    private bool piiGateBusy;

    // Wires the status line, the idle-unload timer and the screenshot detector; called once the layout exists.
    private void InitPrivacy()
    {
        piiFilter.StatusChanged += () => OnUi(UpdatePrivacyStatus);
        piiIdle.Tick += (_, _) => piiFilter.UnloadIfIdle(DateTimeOffset.UtcNow);
        piiIdle.Start();
        ApplyPrivacyDetector();
        InitModelsTab();
        UpdatePrivacyStatus();
    }

    // The screenshot detector is registered only while the switch is on, so result lists never name a detector that did not run.
    private void ApplyPrivacyDetector()
    {
        ScreenLook.ExtraDetectors.Remove(piiDetector);
        if (piiFilter.Enabled) ScreenLook.ExtraDetectors.Add(piiDetector);
    }

    private void AddPrivacyMenuItem(ContextMenuStrip menu)
    {
        var item = new ToolStripMenuItem("Remove private information before sending (local model)") { Checked = piiFilter.Enabled };
        item.Click += (_, _) =>
        {
            try
            {
                piiFilter.SetEnabled(!item.Checked);
                item.Checked = piiFilter.Enabled;
                ApplyPrivacyDetector();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Append("Settings", e.Message); }
        };
        menu.Items.Add(item);
    }

    private void UpdatePrivacyStatus() => privacyStatus.Text = piiFilter.Status switch
    {
        PrivacyStatus.Off => $"Private-information filter: OFF - text, files and screenshots go to {Edition.Current.EngineLabel} unchecked",
        PrivacyStatus.Ready => "Private-information filter: on (the local model loads when needed)",
        PrivacyStatus.Loading => "Private-information filter: loading the local model...",
        PrivacyStatus.Active => "Private-information filter: ACTIVE (local model loaded)",
        _ => $"Private-information filter: FAILED on the last check ({piiFilter.LastFailure}); you are asked before anything is sent unchecked"
    };

    // Replaces private items in the text (and in plain-text attachments) with placeholders. Returns the text to send, or null when the
    // check could not run and the user chose to hold it. Never throws.
    private async Task<string?>     PrivacyGateAsync(string text, string what, string source, IEnumerable<PasteItem>? files = null)
    {
        if (!piiFilter.Enabled) return text;
            var result = await piiFilter.CleanAsync(text, source);
        var failure = result.Failure;
        foreach (var item in files ?? [])
            if (!item.Reference && item.Kind == "file") failure ??= (await piiFilter.CleanFileAsync(item.Path)).Failure;
        if (failure == null) return result.Text;
        return ConfirmUnchecked(what, failure) ? text : null;
    }

    // Tells the user the check could not run and asks: Yes sends it as it is, No (the default) holds it. Works from any thread.
    private bool ConfirmUnchecked(string what, string reason)
    {
        Func<bool> ask = () => MessageBox.Show(this, $"The private-information filter could not check {what}:\n{reason}\n\nYes = send it as it is.\nNo = hold it (nothing is sent).",
            "Private-information filter", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        var send = InvokeRequired ? (bool)Invoke(ask) : ask();
        OnUi(() => Append("Private-information filter", $"Could not check {what} ({reason}). " + (send ? "Sent as it is at your choice." : "Held; nothing was sent.")));
        return send;
    }

    // Screenshot check after the capture: when the model could not run, ask before the image reaches the engine; a held image is deleted.
    private void GateScreenshot(ScreenLookResult result)
    {
        if (piiDetector.LastFailure is not { } failure) return;
        if (ConfirmUnchecked("this screenshot", failure)) return;
        try { File.Delete(result.Path); } catch (IOException) { /* it stays in the capped screens folder */ }
        throw new InvalidOperationException("The user held the screenshot because the private-information filter could not check it.");
    }
}
