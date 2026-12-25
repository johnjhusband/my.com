// Policy for when the Whisper model stays loaded in memory versus being unloaded after idling.
namespace MyDot;

// When the Foundry Whisper model should be in memory. Whisper is ~1 GB resident, so it is released after a configurable idle
// period outside Listening/Dictating and reloaded on demand. Audio captured while it reloads is kept (listening queue,
// dictation buffer) and transcribed afterwards. Pure policy so it is testable without models or a microphone.
internal static class WhisperResidency
{
    /// <summary>Default idle period in minutes before an unneeded model is unloaded, and the maximum allowed setting; 0 means never unload.</summary>
    public const int DefaultIdleMinutes = 10, MaxIdleMinutes = 240;

    // Listening (and dictation inside it) needs Whisper; Private, Paused, Meeting, No mic, Off and needs-consent do not.
    public static bool Wanted(ListenState state) => state is ListenState.Listening or ListenState.Dictating;

    /// <summary>Clamps an idle setting: values at or below 0 become 0 (never unload), larger values are capped at <see cref="MaxIdleMinutes"/>.</summary>
    public static int NormalizeMinutes(int minutes) => minutes <= 0 ? 0 : Math.Min(minutes, MaxIdleMinutes);

    /// <summary>True when the loaded model is idle, not needed by the state, and unused for at least the idle period since the later of <paramref name="unneededSince"/> and <paramref name="lastUsed"/>.</summary>
    /// <param name="unneededSince">When the state stopped needing Whisper; null while it is needed.</param>
    /// <param name="lastUsed">Time of the last transcription or load.</param>
    public static bool ShouldUnload(ListenState state, bool loaded, bool busy, int idleMinutes, DateTimeOffset? unneededSince, DateTimeOffset lastUsed, DateTimeOffset now)
    {
        var minutes = NormalizeMinutes(idleMinutes);
        if (minutes == 0 || !loaded || busy || Wanted(state) || unneededSince == null) return false;
        var since = unneededSince.Value > lastUsed ? unneededSince.Value : lastUsed;
        return now - since >= TimeSpan.FromMinutes(minutes);
    }

    /// <summary>True when listening needs a Whisper model that is not in memory and can be reloaded.</summary>
    public static bool ShouldReload(ListenState state, bool loaded, bool canReload) => !loaded && canReload && Wanted(state);
}