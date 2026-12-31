namespace Sa.Media.Echo.Core;

/// <summary>Processes stereo recordings using the registered Echo settings.</summary>
internal sealed class EchoSeparator : IEchoSeparator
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
    public Task SeparateAsync(string inputPath, string? outputPath, CancellationToken cancellationToken)
        => CrossFeedSeparator.ExecuteAsync(_defaults with { InputPath = inputPath, OutputPath = outputPath }, cancellationToken);

    public Task SeparateAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        if (!input.CanRead || !output.CanWrite || ReferenceEquals(input, output))
            throw new ArgumentException("Expected distinct readable input and writable output streams.");
        return SeparateCoreAsync(input, output, cancellationToken);
    }

    private async Task SeparateCoreAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var spool = input.CanSeek ? null : WaveSpool.Create();
        if (spool != null)
        {
            await input.CopyToAsync(spool, cancellationToken).ConfigureAwait(false);
            spool.Position = 0;
        }
        await CrossFeedSeparator.ProcessAsync(new EchoInput(spool ?? input), new EchoOutput(output), _defaults, cancellationToken)
            .ConfigureAwait(false);
    }
}
