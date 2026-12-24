namespace MyDot;

// When the Foundry Whisper model should be in memory. Whisper is ~1 GB resident, so it is released after a configurable idle
// period outside Listening/Dictating and reloaded on demand. Audio captured while it reloads is kept (listening queue,
// dictation buffer) and transcribed afterwards. Pure policy so it is testable without models or a microphone.
internal static class WhisperResidency
{
    public const int DefaultIdleMinutes = 10, MaxIdleMinutes = 240;

    // Listening (and dictation inside it) needs Whisper; Private, Paused, Meeting, No mic, Off and needs-consent do not.
    public static bool Wanted(ListenState state) => state is ListenState.Listening or ListenState.Dictating;

    public static int NormalizeMinutes(int minutes) => minutes <= 0 ? 0 : Math.Min(minutes, MaxIdleMinutes);

    // unneededSince: when the state stopped needing Whisper (null while needed). lastUsedUtc: last transcription or load.
    public static bool ShouldUnload(ListenState state, bool loaded, bool busy, int idleMinutes, DateTimeOffset? unneededSince, DateTimeOffset lastUsed, DateTimeOffset now)
    {
        var minutes = NormalizeMinutes(idleMinutes);
        if (minutes == 0 || !loaded || busy || Wanted(state) || unneededSince == null) return false;
        var since = unneededSince.Value > lastUsed ? unneededSince.Value : lastUsed;
        return now - since >= TimeSpan.FromMinutes(minutes);
    }

    // True when listening needs a Whisper that is not in memory and can be reloaded.
    public static bool ShouldReload(ListenState state, bool loaded, bool canReload) => !loaded && canReload && Wanted(state);
}