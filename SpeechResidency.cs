namespace MyDot;

// When the Foundry Whisper model should be in memory. Whisper is ~1 GB resident, so it is released after a configurable idle
// period outside Listening/Dictating and reloaded on demand. Audio captured while it reloads is kept (listening queue,
// dictation buffer) and transcribed afterwards. Pure policy so it is testable without models or a microphone.
internal static class WhisperResidency
{
    public const int DefaultIdleMinutes = 10, MaxIdleMinutes = 240;
    // After leaving Private, Parakeet gets this long to load before Whisper is reloaded as the fallback.
    public static readonly TimeSpan ParakeetGrace = TimeSpan.FromSeconds(20);

    public static int NormalizeMinutes(int minutes) => minutes <= 0 ? 0 : Math.Min(minutes, MaxIdleMinutes);

    // unneededSince: when the state stopped needing Whisper (null while needed). lastUsedUtc: last transcription or load.
    public static bool ShouldUnload(ListenState state, bool loaded, bool busy, int idleMinutes, DateTimeOffset? unneededSince, DateTimeOffset lastUsed, DateTimeOffset now)
    {
        var minutes = NormalizeMinutes(idleMinutes);
        if (minutes == 0 || !loaded || busy || ParakeetResidency.Wanted(state) || unneededSince == null) return false;
        var since = unneededSince.Value > lastUsed ? unneededSince.Value : lastUsed;
        return now - since >= TimeSpan.FromMinutes(minutes);
    }

    // True when listening needs a Whisper that is not in memory: Parakeet is not going to serve (setting, failure) or has had its grace.
    public static bool ShouldReload(ListenState state, bool loaded, bool canReload, bool parakeetUsable, bool parakeetLoading, TimeSpan wantedFor)
    {
        if (loaded || !canReload || !ParakeetResidency.Wanted(state)) return false;
        if (parakeetUsable) return false;
        return !(parakeetLoading && wantedFor < ParakeetGrace);
    }
}

// Opt-in single engine (ListeningSettings.ParakeetOnly): Parakeet does dictation and listening, Whisper only if Parakeet cannot.
internal static class SingleEngine
{
    public static bool Effective(ListeningSettings settings) =>
        settings.ParakeetOnly && settings.ConsentAcknowledgedUtc != null && Environment.GetEnvironmentVariable("MYDOT_NO_PARAKEET") != "1";

    // Whisper is skipped at startup only in single-engine mode; it stays available through LocalSpeech.Defer.
    public static bool DeferWhisperAtStartup(ListeningSettings settings) => Effective(settings);
}
