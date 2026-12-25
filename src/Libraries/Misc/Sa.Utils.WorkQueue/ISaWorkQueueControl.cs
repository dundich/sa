namespace Sa.Utils.WorkQueue;

/// <summary>Controls a result queue without depending on its input and result types.</summary>
public interface ISaWorkQueueControl
{
    /// <summary>Whether the queue is accepting requests, including while paused.</summary>
    bool IsEnabled { get; }

    /// <summary>Target reader count. Zero pauses the queue. Positive values are capped at MaxConcurrency.</summary>
    int ConcurrencyLimit { get; set; }

    /// <summary>Upper bound on the number of readers, including readers finishing a previous item.</summary>
    int MaxConcurrency { get; }

    /// <summary>Current state of the reader pool.</summary>
    SaWorkPoolState PoolState { get; }

    /// <summary>Set the reader limit to zero. ReaderCancelMode determines how active work is treated.</summary>
    void PauseProcessing();

    /// <summary>Restore the last positive limit, or one reader if initially paused. A stopped queue stays stopped.</summary>
    void ResumeProcessing();

    /// <summary>Close admission, cancel pending requests and request cancellation of running work.</summary>
    Task ShutdownAsync();
}
