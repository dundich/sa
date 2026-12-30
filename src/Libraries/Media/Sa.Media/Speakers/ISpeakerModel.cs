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
}
