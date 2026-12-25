using System.Text.Json;

namespace MyDot;

// Builds the Conversation tab's display items from stored entries (grouping, collapsing, summaries). No UI dependencies.
/// <summary>The role of a rendered block in the Conversation tab.</summary>
internal enum ViewKind { TurnHeader, Reply, Note }

// One rendered block of the Conversation tab. Pure data so the grouping rules can be self-tested.
internal sealed record ViewItem(ViewKind Kind, string EntryId, string Heading, DateTimeOffset Time, string Body,
    bool Final, bool Latest, bool Collapsible, bool Collapsed, string Summary);

/// <summary>Static rules that turn conversation entries into <see cref="ViewItem"/>s.</summary>
internal static class ConversationView
{
    /// <summary>Thresholds: text over LongChars characters (or at least LongLines lines) is "long"; collapsed summaries are cut to SummaryChars.</summary>
    internal const int LongChars = 800, LongLines = 12, SummaryChars = 150;

    // Step-by-step updater lines never appear in the Conversation; only failures, rollbacks and the post-relaunch "Updated to" do.
    private static readonly string[] VisibleUpdateNotices =
    {
        "Updated to ", "Update was not installed", "Release validation failed", "Update to v", "Rolled back to ",
        "Rollback ", "No earlier known-good", "Rollback was not started"
    };
    /// <summary>True for step-by-step software-update progress entries, which are hidden from the Conversation.</summary>
    internal static bool IsUpdateProgress(ConversationEntry e) => e.Who == "Software update" &&
        !VisibleUpdateNotices.Any(prefix => e.Text.StartsWith(prefix, StringComparison.Ordinal)) &&
        !(e.Text.StartsWith('v') && e.Text.Contains("was rolled back earlier and is blocked", StringComparison.Ordinal));

    private enum Turn { None, User, Startup, Worker, Recovery }

    /// <summary>Orders entries by time and builds display items; startup, recovery, worker and intermediate replies are collapsible when <paramref name="hideDetails"/> is set, unless their id is in <paramref name="expanded"/>.</summary>
    /// <param name="heard">Ids of requests that came from voice; their text is prefixed with "[heard]".</param>
    internal static List<ViewItem> Build(IEnumerable<ConversationEntry> entries, bool hideDetails, ISet<string> expanded, ISet<string>? heard = null)
    {
        var ordered = entries.Where(e => !IsUpdateProgress(e)).OrderBy(e => e.Timestamp)
            .Select(e => heard != null && e.Who == "You" && heard.Contains(e.Id) ? e with { Text = "[heard] " + e.Text } : e).ToList();
        var items = new List<ViewItem>();
        var turn = Turn.None;
        var lastReplyAt = new Dictionary<int, int>(); // turn number -> index in ordered of its final reply
        var number = 0;
        var turnOf = new int[ordered.Count];
        var kindOf = new Turn[ordered.Count];
        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            if (e.Who == "You") { turn = Classify(e.Text); number++; }
            turnOf[i] = number; kindOf[i] = turn;
            if (e.Who == "myDot") lastReplyAt[number] = i;
        }
        var latest = lastReplyAt.Where(p => kindOf[p.Value] != Turn.Startup && kindOf[p.Value] != Turn.Recovery)
            .Select(p => p.Value).DefaultIfEmpty(-1).Max();

        for (var i = 0; i < ordered.Count; i++)
        {
            var e = ordered[i];
            var kind = kindOf[i];
            var noiseTurn = kind is Turn.Startup or Turn.Recovery;
            if (e.Who == "You")
            {
                var (summary, noisy) = kind switch
                {
                    Turn.Startup => ("myDot startup turn", true),
                    Turn.Recovery => ("myDot recovery turn", true),
                    Turn.Worker => (WorkerSummary(e.Text), true),
                    _ => (IsLong(e.Text) ? $"Long or pasted request ({e.Text.Length:N0} characters): {Brief(e.Text)}" : Brief(e.Text), IsLong(e.Text))
                };
                items.Add(Make(ViewKind.TurnHeader, e, kind == Turn.User ? "You" : "System",
                    summary, noisy, false, false, hideDetails, expanded));
            }
            else if (e.Who == "myDot")
            {
                var final = lastReplyAt.TryGetValue(turnOf[i], out var at) && at == i;
                if (noiseTurn)
                    items.Add(Make(ViewKind.Reply, e, $"{Edition.Current.AssistantName} (automatic reply)", "Reply to " + (kind == Turn.Startup ? "startup turn" : "recovery turn") + ": " + Brief(Markdown.Plain(e.Text)), true, false, false, hideDetails, expanded));
                else if (final)
                    items.Add(Make(ViewKind.Reply, e, $"{Edition.Current.AssistantName} - ANSWER", Brief(Markdown.Plain(e.Text)), false, true, i == latest, false, expanded));
                else
                    items.Add(Make(ViewKind.Reply, e, $"{Edition.Current.AssistantName} (earlier in this turn)", Brief(Markdown.Plain(e.Text)), true, false, false, hideDetails, expanded));
            }
            else
            {
                // Host-generated notices are one muted "System" voice, never a second assistant.
                var notice = e with { Text = $"{e.Who}: {e.Text}" };
                items.Add(Make(ViewKind.Note, notice, "System", Brief(notice.Text), true, false, false, hideDetails, expanded));
            }
        }
        return items;
    }

    private static ViewItem Make(ViewKind kind, ConversationEntry e, string heading, string summary, bool collapsible, bool final, bool latest,
        bool hideDetails, ISet<string> expanded)
    {
        var collapsed = collapsible && hideDetails && !expanded.Contains(e.Id);
        return new ViewItem(kind, e.Id, heading, e.Timestamp, e.Text, final, latest, collapsible && hideDetails, collapsed, summary);
    }

    private static Turn Classify(string text)
    {
        var t = text.TrimStart();
        if (t.StartsWith("[myDot startup]", StringComparison.Ordinal)) return Turn.Startup;
        if (t.StartsWith("[worker update]", StringComparison.Ordinal)) return Turn.Worker;
        if (t.StartsWith("[myDot recovery]", StringComparison.Ordinal)) return Turn.Recovery;
        return Turn.User;
    }

    /// <summary>True when the text exceeds the long-character or long-line threshold.</summary>
    internal static bool IsLong(string text) => text.Length > LongChars || text.Count(c => c == '\n') >= LongLines;

    /// <summary>Collapses text to one line, truncated to SummaryChars with an ellipsis.</summary>
    internal static string Brief(string text)
    {
        var one = string.Join(" ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return one.Length <= SummaryChars ? one : one[..SummaryChars].TrimEnd() + "...";
    }

    /// <summary>One-line summary of a worker-update message using its JSON "objective" and "state"; falls back to "Worker update".</summary>
    internal static string WorkerSummary(string text)
    {
        try
        {
            var start = text.IndexOf('{');
            if (start >= 0)
            {
                using var doc = JsonDocument.Parse(text[start..]);
                var root = doc.RootElement;
                var title = root.TryGetProperty("objective", out var o) && o.ValueKind == JsonValueKind.String ? Brief(o.GetString()!) : "";
                if (title.Length > 80) title = title[..80].TrimEnd() + "...";
                var state = root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "update";
                return title.Length > 0 ? $"Worker update: {title} - {state}" : $"Worker update: {state}";
            }
        }
        catch (JsonException) { }
        return "Worker update";
    }
}
