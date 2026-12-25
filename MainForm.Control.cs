using System.Text.Json;

namespace MyDot;

// Local computer control (backlog B1). Off by default: nothing here exists until data\control-settings.json says enabled.
// The user alone grants scopes, sees every action, answers confirmations and holds the kill switch (Ctrl+Alt+K).
internal sealed partial class MainForm
{
    private readonly HotKey killHotkey = new(0x4D47);
    private bool controlEnabled, controlKilled, controlHotkeyOk;
    private readonly List<(string Id, string Label)> controlGrants = new();
    private readonly List<string> controlRecent = new();
    private ListBox? controlGrantList, controlLog;
    private Label? controlStatusLabel;

    private string ControlSettingsPath => Path.Combine(root, "data", "control-settings.json");
    private string ControlActivityPath => Path.Combine(root, "data", "control", "activity.jsonl");

    // Reads the on/off flag from control-settings.json; any missing or invalid file means off.
    private bool ReadControlEnabled()
    {
        try
        {
            if (!File.Exists(ControlSettingsPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(ControlSettingsPath));
            return doc.RootElement.TryGetProperty("enabled", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return false; }
    }

    // Registers the Ctrl+Alt+K kill-switch hotkey (only when control is enabled).
    private void InitControl()
    {
        controlEnabled = ReadControlEnabled();
        if (!controlEnabled) return;
        killHotkey.Pressed += () => OnUi(() => _ = SendControlAsync(new { type = "control-kill" }));
        try { killHotkey.Register(2 | 1, 0x4B); controlHotkeyOk = true; }
        catch (Exception) { controlHotkeyOk = false; Append("Computer control", "The Ctrl+Alt+K kill-switch shortcut is taken by another app. Use the KILL button in Settings > Computer control."); }
    }

    private async Task SendControlAsync(object command)
    {
        try { await runtime.SendAsync(command); }
        catch (Exception e) { Append("Computer control", "Could not reach the runtime: " + e.Message); }
    }

    // Applies a control-state message from the runtime (enabled, killed, active grants) and refreshes the open dialog.
    private void HandleControlState(JsonElement message)
    {
        controlEnabled = message.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True;
        controlKilled = message.TryGetProperty("killed", out var k) && k.ValueKind == JsonValueKind.True;
        var wasGranted = controlGrants.Count;
        controlGrants.Clear();
        if (message.TryGetProperty("grants", out var grants) && grants.ValueKind == JsonValueKind.Array)
            foreach (var g in grants.EnumerateArray())
                controlGrants.Add((g.GetProperty("id").GetString()!, $"{g.GetProperty("kind").GetString()}: {g.GetProperty("target").GetString()} ({g.GetProperty("mode").GetString()}, {g.GetProperty("minutesLeft").GetInt32()} min left)"));
        if (controlKilled && wasGranted > 0) Append("Computer control", "KILL: all computer-control permissions were removed and the controlled browser was closed.");
        RefreshControlDialog();
    }

    // Appends one runtime activity entry to the in-memory log (last 200) and the open dialog's list.
    private void HandleControlActivity(JsonElement message)
    {
        if (!message.TryGetProperty("entry", out var e)) return;
        var line = $"{DateTime.Now:HH:mm:ss}  {e.GetProperty("tool").GetString()}  [{e.GetProperty("scope").GetString()}]  {e.GetProperty("outcome").GetString()}  {e.GetProperty("detail").GetString()}";
        controlRecent.Add(line);
        if (controlRecent.Count > 200) controlRecent.RemoveAt(0);
        controlLog?.Items.Add(line);
        if (controlLog is { Items.Count: > 0 }) controlLog.TopIndex = controlLog.Items.Count - 1;
    }

    // Irreversible actions: the model asks, only this dialog can say yes. The default button is No.
    private void HandleControlRequest(JsonElement message)
    {
        var id = message.GetProperty("id").GetString()!;
        var text = message.TryGetProperty("args", out var a) && a.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var yes = MessageBox.Show(this, text + "\n\nAllow this one action?", $"{Edition.Current.AssistantName} wants to do something you cannot undo",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        Append("Computer control", yes ? "You allowed: " + text : "You declined: " + text);
        _ = SendVoiceResponseAsync(id, yes, null);
    }

    private void RefreshControlDialog()
    {
        if (controlGrantList == null || controlGrantList.IsDisposed) return;
        controlGrantList.Items.Clear();
        foreach (var g in controlGrants) controlGrantList.Items.Add(g.Label);
        if (controlStatusLabel != null) controlStatusLabel.Text = !controlEnabled ? "Computer control is OFF." : controlKilled ? "Stopped by KILL. Nothing is allowed until you add a permission." : controlGrants.Count == 0 ? "ON, but nothing is allowed yet." : $"ON. {controlGrants.Count} permission(s) active.";
    }

    // Modal dialog for managing the on/off setting, permission grants, the kill button and the activity log.
    private void ShowControlSettings()
    {
        var enable = new CheckBox { Text = $"Let {Edition.Current.AssistantName} use my computer (takes effect after Restart runtime). Off by default.", Checked = ReadControlEnabled(), AutoSize = true, Dock = DockStyle.Top };
        controlStatusLabel = new Label { Dock = DockStyle.Top, Height = 24 };
        controlGrantList = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Active permissions" };
        controlLog = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true, AccessibleName = "Activity log" };
        foreach (var line in ReadActivityTail()) controlLog.Items.Add(line);
        foreach (var line in controlRecent) controlLog.Items.Add(line);

        var kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 80, AccessibleName = "Kind" }; kind.Items.AddRange(new object[] { "site", "app" }); kind.SelectedIndex = 0;
        var target = new TextBox { Width = 190, AccessibleName = "Site host or app name, for example example.com or notepad" };
        var mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70, AccessibleName = "Mode" }; mode.Items.AddRange(new object[] { "read", "act" }); mode.SelectedIndex = 0;
        var minutes = new NumericUpDown { Minimum = 1, Maximum = 240, Value = 15, Width = 60, AccessibleName = "Minutes" };
        var add = new Button { Text = "Allow", AutoSize = true };
        add.Click += async (_, _) =>
        {
            if (!controlEnabled) { MessageBox.Show(this, "Turn computer control on and restart the runtime first.", "Computer control"); return; }
            if (string.IsNullOrWhiteSpace(target.Text)) return;
            await SendControlAsync(new { type = "control-grant", kind = kind.SelectedItem, target = target.Text.Trim(), mode = mode.SelectedItem, minutes = (int)minutes.Value });
            Append("Computer control", $"You allowed {mode.SelectedItem} access to {kind.SelectedItem} {target.Text.Trim()} for {minutes.Value} minutes.");
        };
        var revoke = new Button { Text = "Remove selected", AutoSize = true };
        revoke.Click += async (_, _) =>
        {
            if (controlGrantList.SelectedIndex is >= 0 and var i && i < controlGrants.Count) await SendControlAsync(new { type = "control-revoke", id = controlGrants[i].Id });
        };
        var kill = new Button { Text = controlHotkeyOk ? "KILL (Ctrl+Alt+K)" : "KILL", AutoSize = true, BackColor = Color.Firebrick, ForeColor = Color.White, Font = new Font("Segoe UI", 10, FontStyle.Bold) };
        kill.Click += async (_, _) => await SendControlAsync(new { type = "control-kill" });
        var row = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, WrapContents = false };
        row.Controls.AddRange(new Control[] { new Label { Text = "Allow", AutoSize = true, Margin = new Padding(3, 8, 3, 0) }, mode, kind, target, new Label { Text = "for", AutoSize = true, Margin = new Padding(3, 8, 3, 0) }, minutes, new Label { Text = "min", AutoSize = true, Margin = new Padding(0, 8, 6, 0) }, add, revoke, kill });
        var note = new Label { Dock = DockStyle.Top, Height = 62, Text = "read = look only. act = click and type (never passwords or card numbers; irreversible steps like send/buy/delete always ask you). myDot never takes screenshots and speaks only itself. Sites open in a separate Edge window with a throw-away profile, not your own. Permissions expire and are never saved." };
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        split.Panel1.Controls.Add(controlGrantList); split.Panel2.Controls.Add(controlLog);
        var save = new Button { Text = "Save on/off setting", Dock = DockStyle.Bottom, Height = 34 };
        save.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ControlSettingsPath)!);
                File.WriteAllText(ControlSettingsPath, JsonSerializer.Serialize(new { enabled = enable.Checked }));
                MessageBox.Show(this, "Saved. Use Settings > Restart runtime for it to take effect." + (enable.Checked ? " Ctrl+Alt+K is the kill switch after restart." : ""), "Computer control");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MessageBox.Show(this, e.Message, "Computer control"); }
        };
        using var dialog = new Form { Text = "Computer control", Width = 820, Height = 620, StartPosition = FormStartPosition.CenterParent, MinimizeBox = false };
        dialog.Controls.Add(split); dialog.Controls.Add(save); dialog.Controls.Add(row); dialog.Controls.Add(note); dialog.Controls.Add(controlStatusLabel); dialog.Controls.Add(enable);
        PaintControls(dialog);
        controlEnabled = enable.Checked && controlEnabled;
        RefreshControlDialog();
        _ = SendControlAsync(new { type = "control-state" });
        dialog.ShowDialog(this);
        controlGrantList = null; controlLog = null; controlStatusLabel = null;
    }

    // Last 60 lines of the persisted activity log, formatted for display; empty on any read problem.
    private IEnumerable<string> ReadActivityTail()
    {
        try
        {
            if (!File.Exists(ControlActivityPath)) return Array.Empty<string>();
            var lines = new List<string>();
            foreach (var raw in File.ReadLines(ControlActivityPath).TakeLast(60))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    var e = doc.RootElement;
                    lines.Add($"{e.GetProperty("at").GetString()}  {e.GetProperty("tool").GetString()}  [{e.GetProperty("scope").GetString()}]  {e.GetProperty("outcome").GetString()}  {e.GetProperty("detail").GetString()}");
                }
                catch (JsonException) { }
            }
            return lines;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }
}
