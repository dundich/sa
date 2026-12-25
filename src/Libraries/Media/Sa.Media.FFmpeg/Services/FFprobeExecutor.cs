using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Sa.Media.FFmpeg.Services;

internal sealed partial class FFprobeExecutor(
    IFFRawExecutor executor,
    ILogger<FFprobeExecutor>? logger = null) : IFFprobeExecutor
{
    public IFFRawExecutor Raw => executor;

    public async Task<(int? channels, int? sampleRate)> GetChannelsAndSampleRateAsync(string filePath, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        filePath = Path.GetFullPath(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"File not found: '{filePath}'.", filePath);

        // -select_streams a:0 обязателен. Без него ffprobe печатает параметры КАЖДОГО потока
        // подряд, и наш парсер заканчивал на последнем — то есть на дорожке с чужом языке.
        var result = await executor.ExecuteCommandAsync(
            $"-v error -select_streams a:0 -show_entries stream=channels,sample_rate -of default=nw=1 {FFmpegArgs.Quote(filePath)}",
            timeout: timeout,
            throwOnError: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        // Ненулевой код уже разобран throwOnError; ветка ниже оставлена как защита от
        // IFFRawExecutor-реализаций, которые код возврата игнорируют.
        if (result.ExitCode != 0)
            throw new ProcessExecutionResultException(result);

        return FFOutputParser.ParseChannelsAndSampleRate(result.StandardOutput);
    }

    public async Task<MediaMetadata> GetFileMetadataAsync(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        filePath = Path.GetFullPath(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"File not found: '{filePath}'.", filePath);

        // Раньше здесь стоял throwOnError: false по умолчанию: на битом/отсутствующем файле
        // возвращался MediaMetadata.Empty, и вызывающий принимал это за «файл без метаданных».
        var output = await executor.ExecuteCommandAsync(
            $"-v error -print_format json -show_streams -show_format {FFmpegArgs.Quote(filePath)}",
            throwOnError: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (output.ExitCode != 0) throw new ProcessExecutionResultException(output);
        try
        {
            return ToMetadata(JsonSerializer.Deserialize(output.StandardOutput,
                FFmpegJsonSerializerContext.Default.FFprobeMetaDataInfo));
        }
        catch (JsonException ex)
        {
            throw InvalidMetadata(filePath, ex);
        }
    }

    public Task<MediaMetadata> GetStreamMetadataAsync(Stream audioStream, string inputFormat, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audioStream);
        FFmpegArgs.ValidateFormatName(inputFormat, nameof(inputFormat));

        return GetMetaInfoCoreAsync(audioStream, inputFormat, cancellationToken);
    }

    private async Task<MediaMetadata> GetMetaInfoCoreAsync(Stream audioStream, string inputFormat, CancellationToken cancellationToken)
    {
        FFprobeMetaDataInfo? data = null;
        JsonException? parseError = null;
        await executor.ExecuteStreamCommandAsync(
            $"-v error -print_format json -show_streams -show_format -f {inputFormat} -i pipe:0",
            audioStream,
            async (output, ct) =>
            {
                try
                {
                    data = await JsonSerializer.DeserializeAsync(output,
                        FFmpegJsonSerializerContext.Default.FFprobeMetaDataInfo, ct).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    // Drain stdout and let the process report a non-zero exit with its stderr first.
                    parseError = ex;
                    await output.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
                }
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (parseError != null) throw InvalidMetadata(inputFormat, parseError);
        return ToMetadata(data);
    }

    private ProcessExecutionException InvalidMetadata(string source, JsonException error)
    {
        if (logger != null) Log.ProbeJsonFailed(logger, error, source);
        return new ProcessExecutionException(0, $"FFprobe returned invalid JSON for '{source}'.", error);
    }

    private static MediaMetadata ToMetadata(FFprobeMetaDataInfo? data)
    {
        if (data?.Format is not { } format)
            throw new ProcessExecutionException(0, "FFprobe returned no format object.");

        return new MediaMetadata
        {
            Duration = format.Duration.StrToDouble(),
            FormatName = format.FormatName,
            BitRate = format.BitRate.StrToInt(),
            Size = format.Size.StrToLong()
        };
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 2002, Level = LogLevel.Warning,
            Message = "Failed to deserialize FFprobe JSON output for '{Source}'.")]
        public static partial void ProbeJsonFailed(ILogger logger, Exception exception, string source);
    }
}
