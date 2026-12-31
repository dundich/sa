namespace Sa.Media.Speakers.Onix;

/// <summary>Settings for the registered separator and its model factories.</summary>
public sealed class OnixSpeakerOptions
{
    /// <summary>Number of intra-operation CPU threads per model.</summary>
    public int Threads { get; set; } = Math.Min(2, Environment.ProcessorCount);
    /// <summary>Local directory used by file-based adapters.</summary>
    public string ModelsDirectory { get; set; } = "models";
    /// <summary>Optional private directory for inference results.</summary>
    public string? CacheDirectory { get; set; }
    /// <summary>Maximum recordings processed concurrently by this separator.</summary>
    public int MaxConcurrentSeparations { get; set; } = 1;

    internal OnixSpeakerOptions Copy() => (OnixSpeakerOptions)MemberwiseClone();
}
