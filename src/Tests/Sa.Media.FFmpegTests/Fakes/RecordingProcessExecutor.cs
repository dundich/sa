using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using System.Diagnostics;
using System.Text;

namespace Sa.Media.FFmpegTests.Fakes;

/// <summary>
/// Подмена <see cref="IProcessExecutor"/>, которая записывает командные строки и возвращает
/// заготовленный ответ, ничего не запуская.
/// <para>
/// Нужна, чтобы проверять состав аргументов FFmpeg без реального процесса. Это единственный
/// способ отличить «флаг есть» от «флага нет, и тест этого не замечает»: запуск настоящего
/// ffmpeg на обоих вариантах завершился бы одинаково успешно.
/// </para>
/// </summary>
internal sealed class RecordingProcessExecutor : IProcessExecutor
{
    readonly List<string> _commands = [];

    internal static string AudioJson(int channels, int rate)
        => $$"""{"format":{"format_name":"wav"},"streams":[{"channels":{{channels}},"sample_rate":"{{rate}}"}]}""";

    /// <summary>Код возврата, которым «процесс» ответит.</summary>
    public int ExitCode { get; set; }
    public TimeSpan? LastTimeout { get; private set; }

    public Action<string[]>? WriteOutputs { get; init; }

    /// <summary>Что процесс напечатал бы в stdout.</summary>
    public string StandardOutput { get; set; } = "";

    /// <summary>Что процесс напечатал бы в stderr.</summary>
    public string StandardError { get; set; } = "";

    /// <summary>Все записанные аргументы, по одному на вызов.</summary>
    public IReadOnlyList<string> Commands => _commands;

    /// <summary>Аргументы последнего вызова. Бросает, если вызовов не было.</summary>
    public string LastCommand => _commands.Count > 0
        ? _commands[^1]
        : throw new InvalidOperationException("Process was never started.");

    public Task<int> ExecuteAsync(
        ProcessStartInfo startInfo,
        Action<string>? outputDataReceived = null,
        Action<string>? errorDataReceived = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _commands.Add(startInfo.Arguments);
        LastTimeout = timeout;

        if (Path.GetFileNameWithoutExtension(startInfo.FileName).Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            var args = FFmpegArgsTests.SplitArguments(startInfo.Arguments).ToArray();
            if (args.Length != 0 && args[^1] != "pipe:1" && args.Contains("-i"))
            {
                string[] paths = args.Where(arg => Path.GetFileName(arg).StartsWith(".sa-ffmpeg-", StringComparison.Ordinal)).ToArray();
                if (WriteOutputs != null)
                {
                    WriteOutputs(paths);
                }
                else if (ExitCode == 0)
                {
                    foreach (string path in paths)
                        File.Copy(args.Contains("mp3") ? "./data/input.mp3" : "./data/12345.wav", path, overwrite: true);
                }
            }
        }

        if (outputDataReceived != null)
        {
            foreach (var line in StandardOutput.Split('\n'))
                outputDataReceived(line);
        }

        errorDataReceived?.Invoke(StandardError);

        return Task.FromResult(ExitCode);
    }

    public async Task<string> ExecuteStdOutAsync(
        ProcessStartInfo startInfo,
        Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _commands.Add(startInfo.Arguments);
        LastTimeout = timeout;

        // Перекачиваем stdin, как это делает настоящий исполнитель, чтобы поток вызывающего
        // действительно читался — иначе тест на «поток не закрыт» ничего не проверял бы.
        await inputStream.CopyToAsync(Stream.Null, cancellationToken).ConfigureAwait(false);

        using var buffer = new MemoryStream(Encoding.UTF8.GetBytes(StandardOutput));
        await onOutput(buffer, cancellationToken).ConfigureAwait(false);

        if (ExitCode != 0)
        {
            throw new ProcessExecutionResultException(
                new ProcessExecutionResult { ExitCode = ExitCode, StandardError = StandardError }, startInfo.Arguments);
        }

        return StandardError;
    }
}
