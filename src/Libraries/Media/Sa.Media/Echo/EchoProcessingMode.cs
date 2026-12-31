namespace Sa.Media.Echo;

/// <summary>
/// Strategies for processing the recording.
/// </summary>
public enum EchoProcessingMode
{
    /// <summary>Picks a strategy from the input size.</summary>
    Auto,

    /// <summary>Favours speed over memory usage.</summary>
    MaximumSpeed,

    /// <summary>Favours low memory usage.</summary>
    MinimumMemory,

    /// <summary>Low memory usage with fast normalization.</summary>
    MinimumMemoryFastNormalize,

    /// <summary>Applies aggressive separation.</summary>
    Aggressive
}
