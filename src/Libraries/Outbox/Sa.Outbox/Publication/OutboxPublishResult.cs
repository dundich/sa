namespace Sa.Outbox.Publication;

/// <summary>Outcome of submitting one message to storage. Delivery is a separate operation.</summary>
public enum OutboxPublishStatus
{
    /// <summary>The write may have succeeded. Check storage or deduplicate before retrying.</summary>
    Unknown,
    /// <summary>Storage acknowledged the write. A caller-owned transaction still needs to commit.</summary>
    Accepted,
    /// <summary>A definite failure prevented the write.</summary>
    Rejected
}

/// <summary>Why an input was definitely not stored.</summary>
public enum OutboxRejectionReason
{
    /// <summary>Publication stopped before this input could be written.</summary>
    NotAttempted,
    /// <summary>Tenant resolution, metadata extraction or serialization failed for this input.</summary>
    InvalidInput,
    /// <summary>Storage refused or rolled back this write.</summary>
    StorageRejected
}

/// <summary>One input and its outcome, in original enumeration order.</summary>
/// <param name="InputIndex">Zero-based index before tenant grouping.</param>
/// <param name="Input">Original input, including repeated references.</param>
/// <param name="TenantId">Resolved tenant, if available.</param>
/// <param name="PayloadId">Payload identifier, if prepared.</param>
/// <param name="TraceId">Resolved trace id, or empty before preparation.</param>
/// <param name="Status">Storage outcome.</param>
/// <param name="Error">Failure or reason for skipping this input.</param>
public readonly record struct OutboxPublishResult<TMessage>(
    int InputIndex, TMessage Input, int? TenantId, string? PayloadId, Guid TraceId,
    OutboxPublishStatus Status, Exception? Error)
{
    /// <summary>Reason code only for rejected inputs. See Error for the diagnostic.</summary>
    public OutboxRejectionReason? Reason { get; init; }
}
