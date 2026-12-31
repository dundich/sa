namespace Sa.Media.Echo;

/// <summary>Shared stereo processing settings. File paths belong to individual calls.</summary>
public sealed class EchoOptions
{
    /// <summary>Processing strategy.</summary>
    public CrossFeedSeparator.ProcessingMode Processing { get; set; }
    /// <summary>Single-speaker threshold in decibels.</summary>
    public double DominanceThresholdDb { get; set; } = 6;
    /// <summary>Positive spectral mask exponent.</summary>
    public double SpectralMaskPower { get; set; } = 4;
    /// <summary>Minimum mask gain in [0, 1].</summary>
    public double MaskFloor { get; set; } = 0.01;
}
