namespace Sa.Utils.WorkQueue;

/// <summary>Controls a fixed set of result queues. The caller retains ownership and disposes each queue.</summary>
public sealed class SaWorkQueueGroup
{
    private readonly ISaWorkQueueControl[] _queues;

    /// <summary>Snapshot the queues, counting repeated references once.</summary>
    public SaWorkQueueGroup(IEnumerable<ISaWorkQueueControl> queues)
    {
        ArgumentNullException.ThrowIfNull(queues);
        _queues = queues.Distinct<ISaWorkQueueControl>(ReferenceEqualityComparer.Instance).ToArray();
        if (Array.Exists(_queues, static queue => queue is null))
            throw new ArgumentException("A queue cannot be null.", nameof(queues));
    }

    /// <summary>Pause each queue using its own reader cancellation policy.</summary>
    public void PauseProcessing()
    {
        foreach (var queue in _queues) queue.PauseProcessing();
    }

    /// <summary>Restore each paused queue's own reader limit.</summary>
    public void ResumeProcessing()
    {
        foreach (var queue in _queues) queue.ResumeProcessing();
    }

    /// <summary>Start shutdown of every queue before waiting for them together.</summary>
    public Task ShutdownAsync() => Task.WhenAll(_queues.Select(static queue => StopAsync(queue)));

    // Capture synchronous failures too, so one queue cannot prevent the others from stopping.
    private static async Task StopAsync(ISaWorkQueueControl queue)
        => await queue.ShutdownAsync().ConfigureAwait(false);
}
