namespace MyDot;

internal enum WakeDeliveryOutcome { Sent, QueuedNotReady }

// The single path from a matched wake request to a live supervisor turn: identical to a typed submit
// (queued in the composer store, then a "submit" message to the runtime), but remembered as "heard".
internal static class WakeDelivery
{
    public static async Task<WakeDeliveryOutcome> SubmitAsync(ConversationStore history, bool ready, Func<object, Task> send, string text)
    {
        var pending = history.QueueHeard(text);
        // Not ready: the pending request is re-sent automatically when the runtime reports ready.
        if (!ready) return WakeDeliveryOutcome.QueuedNotReady;
        await send(new { type = "submit", id = pending.Id, text, attachments = Array.Empty<object>() });
        return WakeDeliveryOutcome.Sent;
    }
}
