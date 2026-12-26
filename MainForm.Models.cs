// "Local models" tab: live view of the privacy filter and the reply rules checker. Shows time, source and counts only, never message text or replaced values.

namespace MyDot;

internal sealed partial class MainForm
{
    private const int ModelLogLimit = 100;
    private readonly Label modelsState = new() { Dock = DockStyle.Top, AutoSize = true, Font = new Font(SystemFonts.DefaultFont, FontStyle.Bold), AccessibleName = "Local models state", Padding = new Padding(0, 0, 0, 8) };
    private readonly ListView privacyChecks = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, MultiSelect = false, HideSelection = false, AccessibleName = "Privacy filter checks" };
    private readonly ListView replyChecks = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, MultiSelect = false, HideSelection = false, AccessibleName = "Reply rule checks" };

    private TabPage BuildModelsPage()
    {
        privacyChecks.Columns.Add("Time", 90); privacyChecks.Columns.Add("Source", 110); privacyChecks.Columns.Add("Spans replaced", 130); privacyChecks.Columns.Add("Result", 120);
        replyChecks.Columns.Add("Time", 90); replyChecks.Columns.Add("Result", 420);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        grid.RowStyles.Add(new(SizeType.AutoSize)); grid.RowStyles.Add(new(SizeType.Absolute, 24)); grid.RowStyles.Add(new(SizeType.Percent, 50));
        grid.RowStyles.Add(new(SizeType.Absolute, 24)); grid.RowStyles.Add(new(SizeType.Percent, 50));
        var bold = new Font(Font, FontStyle.Bold);
        grid.Controls.Add(modelsState, 0, 0);
        grid.Controls.Add(new Label { Text = "Privacy filter checks (newest first; no text shown)", Font = bold, Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomLeft }, 0, 1);
        grid.Controls.Add(privacyChecks, 0, 2);
        grid.Controls.Add(new Label { Text = "Reply rule checks (newest first)", Font = bold, Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomLeft }, 0, 3);
        grid.Controls.Add(replyChecks, 0, 4);
        var page = new TabPage("Local models") { Padding = new Padding(14) };
        page.Controls.Add(grid);
        UpdateModelsState();
        return page;
    }

    private void InitModelsTab()
    {
        piiFilter.CheckCompleted += check => OnUi(() => AddPrivacyCheck(check));
        piiFilter.StatusChanged += () => OnUi(UpdateModelsState);
    }

    private static void AddRow(ListView list, params string[] cells)
    {
        list.Items.Insert(0, new ListViewItem(cells));
        while (list.Items.Count > ModelLogLimit) list.Items.RemoveAt(list.Items.Count - 1);
    }

    private void AddPrivacyCheck(PrivacyCheck check) =>
        AddRow(privacyChecks, check.At.ToString("HH:mm:ss"), check.Source, check.Failed ? "-" : check.Replaced.ToString(), check.Failed ? "failed" : "ok");

    private void AddReplyCheck(IReadOnlyCollection<string> rules) =>
        AddRow(replyChecks, DateTimeOffset.Now.ToString("HH:mm:ss"), rules.Count == 0 ? "pass" : "flagged: " + string.Join(", ", rules));

    private void UpdateModelsState() => modelsState.Text =
        "Privacy filter (GLiNER): " + piiFilter.Status switch
        {
            PrivacyStatus.Off => "off",
            PrivacyStatus.Ready => "unloaded (loads when needed)",
            PrivacyStatus.Loading => "loading",
            PrivacyStatus.Active => piiFilter.Busy ? "loaded, working" : "loaded, idle",
            _ => "failed on the last check"
        } + "     Reply rules checker: ready";
}
