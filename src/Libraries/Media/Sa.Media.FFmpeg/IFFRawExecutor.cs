using Sa.Media.FFmpeg.Services;
using System.Diagnostics;

namespace Sa.Media.FFmpeg;

/// <summary>
/// Interface for executing raw FFmpeg or FFprobe commands.
/// </summary>
public interface IFFRawExecutor
{
    /// <summary>
    /// Gets the full path to the FFmpeg/FFprobe executable used by this executor.
    /// </summary>
    string ExecutablePath { get; }

    /// <summary>
    /// Gets the default timeout duration used for process execution.
    /// </summary>
    TimeSpan DefaultTimeout { get; }

    /// <summary>
    /// Executes a command with the specified arguments asynchronously.
    /// </summary>
    /// <param name="commandArguments">The command-line arguments to pass to the executable.</param>
    /// <param name="throwOnError">If true, throws <see cref="ProcessExecutionResultException"/> when the process exits with a non-zero code. If false, the result is always returned regardless of exit code.</param>
    /// <param name="timeout">Optional timeout for the execution. If not provided, uses <see cref="DefaultTimeout"/>.</param>
    /// <param name="configure">Optional callback that can adjust the <see cref="ProcessStartInfo"/> before the process starts.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the execution.</param>
    /// <returns>A task that represents the asynchronous execution result.</returns>
    Task<ProcessExecutionResult> ExecuteCommandAsync(
        string commandArguments,
        bool throwOnError = false,
        TimeSpan? timeout = null,
        Action<ProcessStartInfo>? configure = null,
        CancellationToken cancellationToken = default);


    /// <summary>
    /// Executes a command with the specified sequence of arguments asynchronously.
    /// Pass each token verbatim, without manual quoting.
    /// </summary>
    /// <param name="commandArguments">An enumerable collection of command-line arguments.</param>
    /// <param name="throwOnError">If true, throws <see cref="ProcessExecutionResultException"/> when the process exits with a non-zero code. If false, the result is always returned regardless of exit code.</param>
    /// <param name="timeout">Optional timeout for the execution. If not provided, uses <see cref="DefaultTimeout"/>.</param>
    /// <param name="configure">Optional callback that can adjust the <see cref="ProcessStartInfo"/> before the process starts.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the execution.</param>
    /// <returns>A task that represents the asynchronous execution result.</returns>
    Task<ProcessExecutionResult> ExecuteAsync(
        IEnumerable<string> commandArguments,
        bool throwOnError = false,
        TimeSpan? timeout = null,
        Action<ProcessStartInfo>? configure = null,
        CancellationToken cancellationToken = default)
        => ExecuteCommandAsync(FFmpegArgs.Join(commandArguments), throwOnError, timeout, configure, cancellationToken);


    /// <summary>
    /// Executes stdout as a stream.
    /// Read stdout inside the callback and honor the supplied token. The caller owns the input stream.
    /// Completion waits for the process and all stream operations. Source and callback errors propagate.
    /// A positive timeout cancels the operation and requests process termination.
    /// </summary>
    Task ExecuteStreamCommandAsync(
        string commandArguments,
        Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput,
        TimeSpan? timeout = null,
        Action<ProcessStartInfo>? configure = null,
        CancellationToken cancellationToken = default);

    /// <summary>Stream stdout using individual argument tokens without manual quoting.</summary>
    Task ExecuteStdOutAsync(
        IEnumerable<string> commandArguments,
        Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput,
        TimeSpan? timeout = null,
        Action<ProcessStartInfo>? configure = null,
        CancellationToken cancellationToken = default)
        => ExecuteStreamCommandAsync(FFmpegArgs.Join(commandArguments), inputStream, onOutput, timeout, configure, cancellationToken);
}
