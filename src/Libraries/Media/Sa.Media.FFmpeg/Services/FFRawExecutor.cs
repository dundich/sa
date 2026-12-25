using System.Diagnostics;
using System.Text;

namespace Sa.Media.FFmpeg.Services;

internal sealed class FFRawExecutor(
    IProcessExecutor executor
    , string executablePath
    , TimeSpan timeout) : IFFRawExecutor
{
    public string ExecutablePath => executablePath;

    public TimeSpan DefaultTimeout => timeout;

    private static ProcessStartInfo GetStartInfo(string path, string arguments)
    {
        return new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
    }

    public Task<ProcessExecutionResult> ExecuteCommandAsync(
        string commandArguments,
        bool throwOnError = false,
        TimeSpan? timeout = null,
        Action<ProcessStartInfo>? configure = null,
        CancellationToken cancellationToken = default)
    {
        var psi = GetStartInfo(ExecutablePath, commandArguments);
        configure?.Invoke(psi);

        return executor.ExecuteWithResultAsync(
            psi,
            throwOnError,
            timeout ?? DefaultTimeout,
            cancellationToken);
    }

    internal async Task ConvertStreamAsync(string command, Stream input, Func<Stream, CancellationToken, Task> onOutput,
        AudioConversionOptions options, CancellationToken cancellationToken)
    {
        string diagnostics = await executor.ExecuteStdOutAsync(GetStartInfo(ExecutablePath, command),
            input, onOutput, options.Timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
        OutputValidation.CheckDiagnostics(options.DecodingErrorPolicy, diagnostics);
    }

    public Task ExecuteStreamCommandAsync(
        string commandArguments,
        Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput,
        TimeSpan? timeout = null,
        Action<ProcessStartInfo>? configure = null,
        CancellationToken cancellationToken = default)
    {
        var psi = GetStartInfo(ExecutablePath, commandArguments);
        configure?.Invoke(psi);
        // Раньше таймаут по умолчанию применялся только к файловым вызовам: потоковые операции
        // висели вечно. Теперь поведение одинаковое.
        return executor.ExecuteStdOutAsync(psi, inputStream, onOutput, timeout ?? DefaultTimeout, cancellationToken);
    }
}
