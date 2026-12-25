namespace Sa.HybridFileStorage.Providers;

/// <summary>Checks and progress reporting for a single authorized transfer. Do not retain callbacks.</summary>
public readonly record struct TransferGuard
{
    private readonly Action? _check;

    internal TransferGuard(bool move, Action check, Action<long>? progress)
    {
        Move = move;
        _check = check;
        Progress = progress;
    }

    /// <summary>Whether the caller requested a move.</summary>
    public bool Move { get; }

    /// <summary>Invoke immediately before commit. Abort on cancellation, revocation or tenant suspension.</summary>
    public Action Check => _check ?? throw new InvalidOperationException("The transfer guard was not initialized by Hybrid.");

    /// <summary>Report cumulative bytes copied when progress is available.</summary>
    public Action<long>? Progress { get; }
}
