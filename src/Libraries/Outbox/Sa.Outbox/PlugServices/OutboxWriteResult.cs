using Sa.Outbox.Publication;

namespace Sa.Outbox.PlugServices;

/// <summary>Provider outcome for one position in a storage chunk.</summary>
public readonly record struct OutboxWriteResult(OutboxPublishStatus Status, Exception? Error = null, OutboxRejectionReason? Reason = null)
{
    /// <summary>Report the same outcome for each item of an atomic write.</summary>
    public static OutboxWriteResult[] All(int count, OutboxPublishStatus status, Exception? error = null, OutboxRejectionReason? reason = null)
    {
        var results = new OutboxWriteResult[count];
        Array.Fill(results, new OutboxWriteResult(status, error, reason));
        return results;
    }

    /// <summary>A count alone cannot identify individual successes when the write is partial.</summary>
    public static OutboxWriteResult[] FromCount(int count, ulong written)
        => written == (ulong)count
            ? All(count, OutboxPublishStatus.Accepted)
            : All(count, OutboxPublishStatus.Unknown,
                new InvalidOperationException($"Storage reported {written} writes for {count} inputs without individual outcomes."));

    /// <summary>Preparation failed at one input before the chunk was dispatched.</summary>
    public static OutboxWriteResult[] PreparationFailed(int count, int index, Exception error)
    {
        var results = All(count, OutboxPublishStatus.Rejected, error, OutboxRejectionReason.NotAttempted);
        results[index] = new(OutboxPublishStatus.Rejected, error, OutboxRejectionReason.InvalidInput);
        return results;
    }
}
