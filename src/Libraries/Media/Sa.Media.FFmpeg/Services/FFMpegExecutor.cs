using System.Runtime.CompilerServices;

namespace Sa.Media.FFmpeg.Services;

internal sealed class FFMpegExecutor(IFFRawExecutor executor, string? writableDirectory = null) : IFFMpegExecutor
{
    // Если задан FFMpegOptions.WritableDirectory, выходной файл без каталога кладём в него:
    // текущий рабочий каталог у службы, в контейнера с read-only rootfs и в процессах
    // без заданного CWD может быть недоступен на запись. Раньше опция существовала,
    // но нигде не читалась.
    readonly string? _writableDirectory = string.IsNullOrWhiteSpace(writableDirectory) ? null : writableDirectory;

    public IFFRawExecutor Executor => executor;

    /// <summary>Разрешает имя выходного файла относительно <see cref="FFMpegOptions.WritableDirectory"/>.</summary>
    string ResolveOutput(string outputFileName) => OutputPaths.Resolve(outputFileName, _writableDirectory);

    // GetVersion/GetFormats/GetCodecs раньше игнорировали код возврата: если ffmpeg не запускался
    // вовсе (битый бандл, noexec на каталоге, чужая платформа), метод возвращал пустую строку,
    // а вызывающий падал где-то дальше с невнятной ошибкой. Теперь причина видна сразу:
    // ProcessExecutionResultException несёт код возврата и хвост stderr.
    public async Task<string> GetVersionAsync(CancellationToken cancellationToken = default)
    {
        var result = await executor.ExecuteAsync("-version", throwOnError: true, cancellationToken: cancellationToken);
        return result.StandardOutput;
    }

    public async Task<string> GetFormatsAsync(CancellationToken cancellationToken = default)
    {
        var result = await executor.ExecuteAsync("-formats", throwOnError: true, cancellationToken: cancellationToken);
        return result.StandardOutput;
    }

    public async Task<string> GetCodecsAsync(CancellationToken cancellationToken = default)
    {
        var result = await executor.ExecuteAsync("-codecs", throwOnError: true, cancellationToken: cancellationToken);
        return result.StandardOutput;
    }

    public Task<string> ConvertToPcmS16LeAsync(
        string inputFileName,
        string outputFileName,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), "pcm_s16le", isOverwrite)
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Wav().BuildFile(),
            timeout, cancellationToken);

    public Task ConvertToPcmS16LeAsync(
        Stream inputStream,
        string inputFormat,
        Func<Stream, CancellationToken, Task> onOutput,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunStreamAsync(
            FFCmd.Pipe(inputFormat, "pcm_s16le")
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Wav().ToString(),
            inputStream, onOutput, timeout, cancellationToken);

    public Task<string> ConvertToMp3Async(
        string inputFileName,
        string outputFileName,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), "libmp3lame", isOverwrite)
                .Raw("-ar 16000 -b:a 128k")
                .Format("mp3").BuildFile(),
            timeout, cancellationToken);

    public Task<string> ConvertToOggAsync(
        string inputFileName,
        string outputFileName,
        bool isLibopus = false,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), isLibopus ? "libopus" : "libvorbis", isOverwrite)
                .Format("ogg").BuildFile(),
            timeout, cancellationToken);

    public Task<string> ConvertToPcmS16LePreservingFormatAsync(
        string inputFileName,
        string outputFileName,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => ConvertToPcmS16LeAsync(
            inputFileName,
            outputFileName,
            outputSampleRate: null,
            outputChannelCount: null,
            isOverwrite,
            timeout,
            cancellationToken);

    public Task<string> ConvertToPcmS16LeRawAsync(
        string inputFileName,
        string outputFileName,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), "pcm_s16le", isOverwrite)
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Format("s16le").BuildFile(),
            timeout, cancellationToken);

    public Task ConvertToPcmS16LeRawAsync(
        Stream inputStream,
        string inputFormat,
        Func<Stream, CancellationToken, Task> onOutput,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunStreamAsync(
            FFCmd.Pipe(inputFormat, "pcm_s16le")
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Format("s16le").ToString(),
            inputStream, onOutput, timeout, cancellationToken);

    public Task<string> ConvertToPcmS32LeAsync(
        string inputFileName,
        string outputFileName,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), "pcm_s32le", isOverwrite)
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Wav().BuildFile(),
            timeout, cancellationToken);

    public Task<string> ConvertToPcmF32LeAsync(
        string inputFileName,
        string outputFileName,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), "pcm_f32le", isOverwrite)
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Wav().BuildFile(),
            timeout, cancellationToken);

    public Task<string> ConvertToPcmF32LeRawAsync(
        string inputFileName,
        string outputFileName,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        bool isOverwrite = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunFileAsync(
            FFCmd.File(inputFileName, ResolveOutput(outputFileName), "pcm_f32le", isOverwrite)
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Format("f32le").BuildFile(),
            timeout, cancellationToken);

    public Task ConvertToPcmF32LeRawAsync(
        Stream inputStream,
        string inputFormat,
        Func<Stream, CancellationToken, Task> onOutput,
        int? outputSampleRate = 16000,
        ushort? outputChannelCount = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
        => RunStreamAsync(
            FFCmd.Pipe(inputFormat, "pcm_f32le")
                .SampleRate(outputSampleRate)
                .Channels(outputChannelCount)
                .Format("f32le").ToString(),
            inputStream, onOutput, timeout, cancellationToken);

    private Task<string> RunFileAsync(FileCommand file, TimeSpan? timeout, CancellationToken cancellationToken)
        => file.ExecuteAsync(executor, timeout, cancellationToken);

    async Task RunStreamAsync(
        string cmd,
        Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
        => await executor.ExecuteStdOutAsync(
            cmd,
            inputStream,
            onOutput,
            timeout: timeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void CheckFiles(string inputFileName, string outputFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputFileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFileName);

        // Сравнение путей должно учитывать регистр той ФС, на которой идёт конвертация.
        // OrdinalIgnoreCase на Linux ловил несуществующую коллизию: /tmp/A.wav и /tmp/a.wav —
        // разные файлы, и отказывать в конвертации было незачем.
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var input = Path.GetFullPath(inputFileName);
        var output = Path.GetFullPath(outputFileName);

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
    }
}
