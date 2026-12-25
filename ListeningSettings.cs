// Persisted settings model for always-on listening, plus the meeting-policy enum.

using System.Text.Json;

namespace MyDot;

/// <summary>How always-on listening behaves while a meeting is detected.</summary>
internal enum MeetingPolicyMode { Follow, AlwaysPrivate, AlwaysListen }

// Persisted user choices for always-on listening (data\listening-settings.json).
/// <summary>User choices for always-on listening, stored locally as JSON and loaded with defaults when missing or unreadable.</summary>
internal sealed class ListeningSettings
{
    /// <summary>Whether always-on listening is turned on.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Whether privacy mode is on.</summary>
    public bool Privacy { get; set; }
    /// <summary>UTC time until which listening is paused, if a timed pause is active.</summary>
    public DateTime? PausedUntilUtc { get; set; }
    /// <summary>Whether listening is paused with no end time.</summary>
    public bool PausedIndefinitely { get; set; }
    /// <summary>Whether listening resumes after the workstation is unlocked.</summary>
    public bool ResumeAfterUnlock { get; set; } = true;
    /// <summary>What to do while a meeting is detected.</summary>
    public MeetingPolicyMode MeetingPolicy { get; set; } = MeetingPolicyMode.Follow;
    /// <summary>Whether captured audio is kept.</summary>
    public bool KeepAudio { get; set; }
    /// <summary>Win32 modifier bit mask for the privacy hotkey (3 = Ctrl+Alt).</summary>
    public uint PrivacyModifiers { get; set; } = 3; // Ctrl+Alt
    /// <summary>Virtual-key code (as a <c>Keys</c> value) for the privacy hotkey.</summary>
    public int PrivacyKey { get; set; } = (int)Keys.P;
    /// <summary>When the user acknowledged the listening consent notice, if they have.</summary>
    public DateTime? ConsentAcknowledgedUtc { get; set; }
    /// <summary>Seconds after a reply during which speech is treated as a follow-up without the wake word; 0 disables.</summary>
    public int FollowUpSeconds { get; set; } = 30; // conversation window after a reply; 0 disables

    // Minutes in Private/Off/Paused/Meeting/No mic with no dictation before the Foundry Whisper model is unloaded (frees ~1 GB).
    // It reloads on demand and audio captured meanwhile is kept and transcribed afterwards. 0 = never unload.
    public int WhisperIdleMinutes { get; set; } = 10;

    // Opt-in wake-word phase 2: sherpa-onnx keyword spotter and Silero VAD vote alongside the text matcher. Default OFF.
    public bool KeywordSpotter { get; set; }
    public string KeywordModelFolder { get; set; } = "";  // empty = data\speech\kws\<default model>
    public string VadModelPath { get; set; } = "";        // empty = data\speech\kws\silero_vad.onnx

    // A wake request stays open while follow-on speech arrives with gaps shorter than this; 0 submits at once.
    public double RequestEndSeconds { get; set; } = 2.5;

    /// <summary>Transcript logs older than this many days are deleted.</summary>
    public const int RetentionDays = 365;
    /// <summary>Upper bound on the length of a single wake request, in seconds.</summary>
    public const int MaxRequestSeconds = 60;

    /// <summary>Reads settings from <paramref name="path"/>, returning defaults if the file is missing or unreadable.</summary>
    public static ListeningSettings Load(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<ListeningSettings>(File.ReadAllText(path)) ?? new();
        }
        catch { /* unreadable settings fall back to defaults */ }
        return new();
    }

    /// <summary>Writes the settings to <paramref name="path"/> via the conversation store's save routine.</summary>
    public void Save(string path) => ConversationStore.Save(path, this);
}
