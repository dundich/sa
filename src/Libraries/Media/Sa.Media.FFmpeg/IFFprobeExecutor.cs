using Sa.Media.FFmpeg.Services;

namespace Sa.Media.FFmpeg;

/// <summary>
/// Interface for executing FFprobe commands to extract audio/video metadata.
/// </summary>
/// <remarks>
/// A non-zero exit raises <see cref="ProcessExecutionResultException"/>. Both metadata overloads
/// raise <see cref="ProcessExecutionException"/> with exit code zero for invalid JSON or missing format.
/// </remarks>
public interface IFFprobeExecutor
{
    /// <summary>
    /// Gets the raw executor used to run FFprobe commands.
    /// </summary>
    IFFRawExecutor Raw { get; }

    /// <summary>
    /// Retrieves the number of audio channels and sample rate from the specified media file.
    /// </summary>
    /// <param name="filePath">Path to the media file.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <param name="timeout">Override the command deadline. Zero or infinite disables it.</param>
    /// <returns>A tuple containing the number of channels and the sample rate (both may be null).</returns>
    Task<(int? channels, int? sampleRate)> GetChannelsAndSampleRateAsync(
        string filePath,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves detailed metadata information about the media file.
    /// </summary>
    /// <param name="filePath">Path to the media file.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A <see cref="MediaMetadata"/> object containing metadata.</returns>
    Task<MediaMetadata> GetFileMetadataAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves detailed metadata information about the media file.
    /// </summary>
    Task<MediaMetadata> GetStreamMetadataAsync(Stream audioStream, string inputFormat, CancellationToken cancellationToken = default);
}
