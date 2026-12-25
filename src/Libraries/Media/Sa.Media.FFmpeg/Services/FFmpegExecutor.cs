using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Sa.Media.FFmpeg.Services;

internal sealed class FFmpegExecutor(FFRawExecutor executor, string? writableDirectory = null) : IFFmpegExecutor
{
    // Если задан FFmpegOptions.WritableDirectory, выходной файл без каталога кладём в него:
    // текущий рабочий каталог у службы, в контейнера с read-only rootfs и в процессах
    // без заданного CWD может быть недоступен на запись. Раньше опция существовала,
    // но нигде не читалась.
    readonly string? _writableDirectory = string.IsNullOrWhiteSpace(writableDirectory) ? null : writableDirectory;

    public IFFRawExecutor Raw => executor;

    /// <summary>Разрешает имя выходного файла относительно <see cref="FFmpegOptions.WritableDirectory"/>.</summary>
    string ResolveOutput(string outputFileName) => OutputPaths.Resolve(outputFileName, _writableDirectory);

    // GetVersion/GetFormats/GetCodecs раньше игнорировали код возврата: если ffmpeg не запускался
    // вовсе (битый бандл, noexec на каталоге, чужая платформа), метод возвращал пустую строку,
    // а вызывающий падал где-то дальше с невнятной ошибкой. Теперь причина видна сразу:
    // ProcessExecutionResultException несёт код возврата и хвост stderr.
    public async Task<string> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var result = await executor.ExecuteCommandAsync("-version", throwOnError: true, cancellationToken: cancellationToken);
        return result.StandardOutput;
    }

    public async Task<string> GetFormatsAsync(CancellationToken cancellationToken = default)
    {
        var result = await executor.ExecuteCommandAsync("-formats", throwOnError: true, cancellationToken: cancellationToken);
        return result.StandardOutput;
    }

    public async Task<string> GetCodecsAsync(CancellationToken cancellationToken = default)
    {
        var result = await executor.ExecuteCommandAsync("-codecs", throwOnError: true, cancellationToken: cancellationToken);
        return result.StandardOutput;
    }

    private static readonly AudioConversionOptions Defaults = new();

    public Task<FileConversionResult> ConvertFileAsync(
        string inputFileName,
        string outputFileName,
        AudioConversionOptions? options = null,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        options ??= Defaults;
        var (codec, muxer) = options.GetEncoding();
        string path = Path.GetFullPath(ResolveOutput(outputFileName));
        var command = FFCmd.File(inputFileName, path, codec, overwrite, options.DecodingErrorPolicy).Audio(options, muxer).BuildFile();
        return ConvertFileCoreAsync(command, null, options, cancellationToken);
    }

    public Task<FileConversionResult> ConvertStreamToFileAsync(Stream inputStream, string inputFormat, string outputFileName,
        AudioConversionOptions? options = null, bool overwrite = true, CancellationToken cancellationToken = default)
    {
        CheckInput(inputStream);
        options ??= Defaults;
        var (codec, muxer) = options.GetEncoding();
        string path = Path.GetFullPath(ResolveOutput(outputFileName));
        var command = FFCmd.Pipe(inputFormat, codec, options.DecodingErrorPolicy, path, overwrite)
            .Audio(options, muxer).BuildFile();
        return ConvertFileCoreAsync(command, inputStream, options, cancellationToken);
    }

    private async Task<FileConversionResult> ConvertFileCoreAsync(FileCommand command, Stream? input,
        AudioConversionOptions options, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        var (diagnostics, size) = await command.ExecuteAsync(executor, input, options.DecodingErrorPolicy,
            options.Timeout, cancellationToken).ConfigureAwait(false);
        return new FileConversionResult(command.First.Destination, options.Format, size, Stopwatch.GetElapsedTime(start), diagnostics);
    }

    public Task<ConversionResult> ConvertStreamAsync(Stream inputStream, string inputFormat, Stream outputStream,
        AudioConversionOptions? options = null, CancellationToken cancellationToken = default)
    {
        CheckInput(inputStream);
        if (ReferenceEquals(inputStream, outputStream))
            throw new ArgumentException("Input and output must be distinct streams.", nameof(outputStream));
        return ConvertStreamAsync(inputStream, inputFormat, CopyTo(outputStream), options, cancellationToken);
    }

    public Task<ConversionResult> ConvertStreamAsync(Stream inputStream, string inputFormat,
        Func<Stream, CancellationToken, Task> onOutput, AudioConversionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        CheckInput(inputStream);
        ArgumentNullException.ThrowIfNull(onOutput);
        options ??= Defaults;
        var (codec, muxer) = options.GetEncoding();
        var command = FFCmd.Pipe(inputFormat, codec, options.DecodingErrorPolicy).Audio(options, muxer).ToString();
        return ConvertStreamCoreAsync(command, inputStream, onOutput, options, cancellationToken);
    }

    public Task<ConversionResult> ConvertFileToStreamAsync(string inputFileName, Stream outputStream,
        AudioConversionOptions? options = null, CancellationToken cancellationToken = default)
        => ConvertFileToStreamAsync(inputFileName, CopyTo(outputStream), options, cancellationToken);

    public Task<ConversionResult> ConvertFileToStreamAsync(string inputFileName,
        Func<Stream, CancellationToken, Task> onOutput, AudioConversionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onOutput);
        options ??= Defaults;
        var (codec, muxer) = options.GetEncoding();
        var command = FFCmd.File(inputFileName, null, codec, false, options.DecodingErrorPolicy).Audio(options, muxer).ToString();
        return ConvertStreamCoreAsync(command, Stream.Null, onOutput, options, cancellationToken);
    }

    private static void CheckInput(Stream inputStream)
    {
        ArgumentNullException.ThrowIfNull(inputStream);
        if (!inputStream.CanRead) throw new ArgumentException("Expected a readable stream.", nameof(inputStream));
    }

    private static Func<Stream, CancellationToken, Task> CopyTo(Stream outputStream)
    {
        ArgumentNullException.ThrowIfNull(outputStream);
        if (!outputStream.CanWrite) throw new ArgumentException("Expected a writable stream.", nameof(outputStream));
        return (output, ct) => output.CopyToAsync(outputStream, ct);
    }

    private async Task<ConversionResult> ConvertStreamCoreAsync(string command, Stream input,
        Func<Stream, CancellationToken, Task> consume, AudioConversionOptions options, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        long bytes = 0;
        bool incomplete = false;
        string diagnostics = await executor.ExecutePipeAsync(command, input, async (output, ct) =>
        {
            using var counted = new CountedOutput(output);
            await consume(counted, ct).ConfigureAwait(false);
            bytes = counted.BytesRead;
            // Drain unread bytes so a real process failure takes precedence over validation.
            if (!counted.ReachedEnd) await counted.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            incomplete = counted.BytesRead != bytes;
        }, options.Timeout, cancellationToken).ConfigureAwait(false);
        OutputValidation.CheckDiagnostics(options.DecodingErrorPolicy, diagnostics);
        if (incomplete) throw new OutputValidationException("The callback did not consume the complete output.");
        if (bytes == 0) throw new OutputValidationException("FFmpeg produced an empty stream.");
        return new ConversionResult(options.Format, bytes, Stopwatch.GetElapsedTime(start), diagnostics);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string CheckFiles(string inputFileName, string? outputFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputFileName);
        if (outputFileName != null) ArgumentException.ThrowIfNullOrWhiteSpace(outputFileName);

        // Сравнение путей должно учитывать регистр той ФС, на которой идёт конвертация.
        // OrdinalIgnoreCase на Linux ловил несуществующую коллизию: /tmp/A.wav и /tmp/a.wav —
        // разные файлы, и отказывать в конвертации было незачем.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var input = Path.GetFullPath(inputFileName);
        var output = outputFileName is null ? null : Path.GetFullPath(outputFileName);

        if (string.Equals(input, output, comparison))
        {
            throw new ArgumentException(
                $"Input and output must be different files, but both are '{input}'. " +
                "Publishing the output would replace the input.",
                nameof(outputFileName));
        }

        // Раньше несуществующий вход доходил до FFmpeg, который падал с exit code 1, а этот код
        // молча проглатывал ошибку. Проверяем здесь — с понятным сообщением.
        if (!File.Exists(input))
            throw new FileNotFoundException($"Input file not found: '{input}'.", input);
        return input;
    }
}
