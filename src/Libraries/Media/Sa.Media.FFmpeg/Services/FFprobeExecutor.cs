using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Sa.Media.FFmpeg.Services;

internal sealed partial class FFprobeExecutor(
    IFFRawExecutor executor,
    ILogger<FFprobeExecutor>? logger = null) : IFFprobeExecutor
{
    public IFFRawExecutor Raw => executor;

    private const string Query = "-v error -select_streams a:0 -of json -show_entries " +
        "stream=codec_name,sample_fmt,channels,sample_rate,bits_per_sample,bits_per_raw_sample,duration,bit_rate" +
        ":format=format_name,duration,bit_rate,size";

    public async Task<AudioInfo> GetAudioInfoAsync(string filePath, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        filePath = Path.GetFullPath(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"File not found: '{filePath}'.", filePath);

        var output = await executor.ExecuteCommandAsync(
            $"{Query} {FFmpegArgs.Quote(filePath)}", timeout: timeout,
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

    public Task<AudioInfo> GetAudioInfoAsync(Stream audioStream, string inputFormat, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audioStream);
        if (!audioStream.CanRead) throw new ArgumentException("Expected a readable stream.", nameof(audioStream));
        FFmpegArgs.ValidateFormatName(inputFormat, nameof(inputFormat));

        return ReadStreamAsync(audioStream, inputFormat, timeout, cancellationToken);
    }

    private async Task<AudioInfo> ReadStreamAsync(Stream audioStream, string inputFormat, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        FFprobeMetaDataInfo? data = null;
        JsonException? parseError = null;
        await executor.ExecuteStreamCommandAsync(
            $"{Query} -f {inputFormat} -i pipe:0",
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
            }, timeout: timeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (parseError != null) throw InvalidMetadata(inputFormat, parseError);
        return ToMetadata(data);
    }

    private OutputValidationException InvalidMetadata(string source, JsonException error)
    {
        if (logger != null) Log.ProbeJsonFailed(logger, error, source);
        return new OutputValidationException($"FFprobe returned invalid JSON for '{source}'.", error);
    }

    private static AudioInfo ToMetadata(FFprobeMetaDataInfo? data)
    {
        if (data?.Format is not { } format)
            throw new OutputValidationException("FFprobe returned no format object.");

        if (data.Streams is not [{ } audio, ..])
            throw new OutputValidationException("FFprobe returned no audio stream.");

        return new AudioInfo(Positive(audio.Channels), Positive(audio.SampleRate.StrToInt()))
        {
            Duration = ParseDuration(audio.Duration) ?? ParseDuration(format.Duration),
            FormatName = format.FormatName,
            CodecName = audio.CodecName,
            SampleFormat = audio.SampleFormat,
            BitsPerSample = Positive(audio.RawBits.StrToInt()) ?? Positive(audio.BitsPerSample),
            BitRate = Positive(audio.BitRate.StrToLong()) ?? Positive(format.BitRate.StrToLong()),
            SizeBytes = format.Size.StrToLong() is >= 0 and { } size ? size : null
        };
    }

    private static int? Positive(int? value) => value is > 0 ? value : null;
    private static long? Positive(long? value) => value is > 0 ? value : null;

    private static TimeSpan? ParseDuration(string? text)
    {
        if (!decimal.TryParse(text, System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds) ||
            seconds > (decimal)long.MaxValue / TimeSpan.TicksPerSecond)
        {
            return null;
        }
        return TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 2002, Level = LogLevel.Warning,
            Message = "Failed to deserialize FFprobe JSON output for '{Source}'.")]
        public static partial void ProbeJsonFailed(ILogger logger, Exception exception, string source);
    }
}
