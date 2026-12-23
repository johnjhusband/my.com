using System.Text.Json;

namespace MyDot;

internal enum MeetingPolicyMode { Follow, AlwaysPrivate, AlwaysListen }

// Persisted user choices for always-on listening (data\listening-settings.json).
internal sealed class ListeningSettings
{
    public bool Enabled { get; set; } = true;
    public bool Privacy { get; set; }
    public DateTime? PausedUntilUtc { get; set; }
    public bool PausedIndefinitely { get; set; }
    public bool ResumeAfterUnlock { get; set; } = true;
    public MeetingPolicyMode MeetingPolicy { get; set; } = MeetingPolicyMode.Follow;
    public bool KeepAudio { get; set; }
    public uint PrivacyModifiers { get; set; } = 3; // Ctrl+Alt
    public int PrivacyKey { get; set; } = (int)Keys.P;
    public DateTime? ConsentAcknowledgedUtc { get; set; }
    public int FollowUpSeconds { get; set; } = 30; // conversation window after a reply; 0 disables
    public string Engine { get; set; } = "auto";   // "auto" = Parakeet with Whisper fallback; "whisper" = Whisper only

    // A wake request stays open while follow-on speech arrives with gaps shorter than this; 0 submits at once.
    public double RequestEndSeconds { get; set; } = 2.5;

    public const int RetentionDays = 365;
    public const int MaxRequestSeconds = 60;

    public static ListeningSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<ListeningSettings>(File.ReadAllText(path)) ?? new();
        }
        catch { /* unreadable settings fall back to defaults */ }
        return new();
    }

    public void Save(string path) => ConversationStore.Save(path, this);
}
