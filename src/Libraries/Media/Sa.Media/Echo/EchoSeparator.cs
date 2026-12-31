namespace Sa.Media.Echo;

/// <summary>Processes stereo recordings using the registered Echo settings.</summary>
public sealed class EchoSeparator
{
    private readonly AudioSeparationOptions _defaults;

    internal EchoSeparator(EchoOptions settings)
    {
        _defaults = new AudioSeparationOptions
        {
            InputPath = string.Empty,
            Processing = settings.Processing,
            DominanceThresholdDb = settings.DominanceThresholdDb,
            SpectralMaskPower = settings.SpectralMaskPower,
            MaskFloor = settings.MaskFloor
        };
    }

    /// <summary>Suppresses cross-feed in a stereo WAV. A null output selects the default sibling path.</summary>
    public Task ExecuteAsync(string inputPath, string? outputPath = null, CancellationToken cancellationToken = default)
        => CrossFeedSeparator.ExecuteAsync(_defaults with { InputPath = inputPath, OutputPath = outputPath }, cancellationToken);
}
