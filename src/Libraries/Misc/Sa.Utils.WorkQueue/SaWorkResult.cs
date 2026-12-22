namespace Sa.Utils.WorkQueue;

/// <summary>Reason for a cancellation or a discarded buffered item.</summary>
public enum SaWorkCancelReason
{
    /// <summary>No cancellation.</summary>
    None,
    /// <summary>The execution token was cancelled.</summary>
    Producer,
    /// <summary>The reader was interrupted during execution.</summary>
    Reader,
    /// <summary>Shutdown discarded buffered work.</summary>
    Shutdown,
    /// <summary>An emergency stop discarded buffered work.</summary>
    ForceCancel
}

/// <summary>A status notification. Error carries an actual exception when available.</summary>
public readonly record struct SaWorkResult(SaWorkStatus Status, SaWorkCancelReason CancelReason, Exception? Error);
