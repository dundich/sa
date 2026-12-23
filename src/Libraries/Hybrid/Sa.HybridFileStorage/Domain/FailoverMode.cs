namespace Sa.HybridFileStorage.Domain;

/// <summary>Provider selection after a failed upload attempt.</summary>
public enum FailoverMode
{
    /// <summary>Propagate the first failure.</summary>
    Disabled,
    /// <summary>Retry timeouts, transient database errors and HTTP transport, 408, 429 or server errors.</summary>
    OnTransientError,
    /// <summary>Retry all provider errors except caller cancellation, subject to stream replayability.</summary>
    OnAnyError
}
