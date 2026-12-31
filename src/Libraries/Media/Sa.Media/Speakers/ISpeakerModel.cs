namespace Sa.Media.Speakers;

/// <summary>
/// A single-input CPU inference adapter for <see cref="TwoSpeakerSeparator"/>.
/// The caller owns the model and its lifetime. Each invocation operates on one mono waveform.
/// </summary>
public interface ISpeakerModel
{
    /// <summary>
    /// Runs one model on normalized samples. Return a new flat array for each call.
    /// See <see cref="TwoSpeakerSeparator"/> for the three model contracts.
    /// </summary>
    float[] Run(float[] input, CancellationToken cancellationToken);

    /// <summary>
    /// Runs on a borrowed input buffer. Implementations must not retain it after returning.
    /// Override this method to avoid copying variable-length input into a new array.
    /// </summary>
    float[] RunBuffered(Memory<float> input, CancellationToken cancellationToken)
        => Run(input.ToArray(), cancellationToken);

    /// <summary>
    /// Reads normalized mono Float32 little-endian samples without a header at the model's rate.
    /// Each result owns its output. The last window is zero-padded only if new samples remain.
    /// The caller owns the stream. No seeking or read-ahead beyond the current window.
    /// </summary>
    /// <param name="input">Readable raw PCM stream, starting at its current position.</param>
    /// <param name="windowSamples">Number of samples required by one inference.</param>
    /// <param name="hopSamples">Advance between windows, from one to the window size.</param>
    /// <param name="cancellationToken">Stops reading and scheduling inference.</param>
    IAsyncEnumerable<float[]> RunStreamAsync(Stream input, int windowSamples, int hopSamples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowSamples);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hopSamples);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(hopSamples, windowSamples);
        return ModelStream.Run(this, input, windowSamples, hopSamples, cancellationToken);
    }
}
