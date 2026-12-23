namespace Sa.Outbox.Delivery;

/// <summary>Metadata and outcome controls for the current single-message invocation.</summary>
/// <remarks>
/// The context is borrowed. Never retain it beyond the returned ValueTask. Successful completion
/// without an explicit outcome acknowledges the message. An explicit outcome survives a later
/// noncritical exception. Host cancellation still interrupts delivery.
/// </remarks>
public interface IDeliveryContext
{
    /// <summary>Identifier of the published message.</summary>
    Guid OutboxId { get; }

    /// <summary>Trace identifier recorded at publication.</summary>
    Guid TraceId { get; }

    /// <summary>Application-defined payload identifier.</summary>
    string PayloadId { get; }

    /// <summary>Tenant that owns the message.</summary>
    int TenantId { get; }

    /// <summary>Number of previous attempts recorded by the provider.</summary>
    int Attempt { get; }

    /// <summary>Defer delivery without consuming an attempt.</summary>
    void Postpone(TimeSpan postpone, string? message = null);

    /// <summary>Schedule another attempt after the given delay.</summary>
    void Retry(TimeSpan postpone, string? message = null);

    /// <summary>Report a recoverable failure with an optional delay.</summary>
    void Warn(Exception exception, string? message = null, TimeSpan? postpone = null);

    /// <summary>Record a permanent failure.</summary>
    void Fail(Exception exception, string? message = null);

    /// <summary>Intentionally skip the message without retrying.</summary>
    void Aborted(string? message = null);
}
