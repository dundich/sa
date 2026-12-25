using Sa.Media.FFmpeg.Services;

namespace Sa.Media.FFmpeg;

/// <summary>
/// Interface for executing FFmpeg commands to extract audio/video.
/// </summary>
/// <remarks>
/// File conversions validate a temporary sibling before publishing it with a single move.
/// Invalid output raises <see cref="ProcessExecutionException"/> with exit code zero.
/// A non-zero exit raises <see cref="ProcessExecutionResultException"/> for both files and streams.
/// </remarks>
public interface IFFmpegExecutor
{
    /// <summary>
    /// Gets the executor responsible for running FFmpeg commands in raw mode.
    /// </summary>
    IFFRawExecutor Raw { get; }

    /// <summary>
    /// Gets the version of FFmpeg by executing the <c>ffmpeg -version</c> command.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A string containing the FFmpeg version output (standard output).</returns>
    Task<string> GetVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a list of supported formats by executing the <c>ffmpeg -formats</c> command.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A string containing the list of supported formats (standard output).</returns>
    Task<string> GetFormatsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a list of supported codecs by executing the <c>ffmpeg -codecs</c> command.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A string containing the list of supported codecs (standard output).</returns>
    Task<string> GetCodecsAsync(CancellationToken cancellationToken = default);

    /// <summary>Validate and atomically publish a file. An existing file with overwrite disabled causes IOException.</summary>
    Task<FileConversionResult> ConvertFileAsync(
        string inputFileName,
        string outputFileName,
        AudioConversionOptions? options = null,
        bool overwrite = true,
        CancellationToken cancellationToken = default);

    /// <summary>Read stdout inside the callback, honoring its token. The caller retains ownership of inputStream.</summary>
    Task ConvertStreamAsync(
        Stream inputStream,
        string inputFormat,
        Func<Stream, CancellationToken, Task> onOutput,
        AudioConversionOptions? options = null,
        CancellationToken cancellationToken = default);
}
