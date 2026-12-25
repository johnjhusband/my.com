// Delivers a matched wake request to the supervisor as a normal submit, remembered as "heard".

namespace MyDot;

/// <summary>Result of delivering a wake request: sent now, or queued until the runtime is ready.</summary>
internal enum WakeDeliveryOutcome { Sent, QueuedNotReady }

// The single path from a matched wake request to a live supervisor turn: identical to a typed submit
// (queued in the composer store, then a "submit" message to the runtime), but remembered as "heard".
internal static class WakeDelivery
{
    /// <summary>Queues the heard text in the conversation store and, if the runtime is ready, sends a "submit" message for it.</summary>
    /// <param name="ready">When false the text stays queued and is re-sent automatically once the runtime reports ready.</param>
    public static async Task<WakeDeliveryOutcome> SubmitAsync(ConversationStore history, bool ready, Func<object, Task> send, string text)
    {
        var pending = history.QueueHeard(text);
        // Not ready: the pending request is re-sent automatically when the runtime reports ready.
        if (!ready) return WakeDeliveryOutcome.QueuedNotReady;
        await send(new { type = "submit", id = pending.Id, text, attachments = Array.Empty<object>() });
        return WakeDeliveryOutcome.Sent;
    }
}
