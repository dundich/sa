using System.Text.Json.Serialization;

namespace Sa.Media.FFmpeg.Services;

[JsonSerializable(typeof(FFprobeMetaDataInfo))]
internal partial class FFmpegJsonSerializerContext : JsonSerializerContext { }

internal sealed record FFprobeMetaDataInfo(
    [property: JsonPropertyName("format")] FFprobeFormat? Format,
    [property: JsonPropertyName("streams")] FFprobeAudioStream?[]? Streams
);

internal sealed record FFprobeFormat(
    [property: JsonPropertyName("duration")] string? Duration,
    [property: JsonPropertyName("format_name")] string? FormatName,
    [property: JsonPropertyName("bit_rate")] string? BitRate,
    [property: JsonPropertyName("size")] string? Size
);

internal sealed record FFprobeAudioStream(
    [property: JsonPropertyName("codec_name")] string? CodecName,
    [property: JsonPropertyName("sample_fmt")] string? SampleFormat,
    [property: JsonPropertyName("channels")] int? Channels,
    [property: JsonPropertyName("sample_rate")] string? SampleRate,
    [property: JsonPropertyName("bits_per_sample")] int? BitsPerSample,
    [property: JsonPropertyName("bits_per_raw_sample")] string? RawBits,
    [property: JsonPropertyName("duration")] string? Duration,
    [property: JsonPropertyName("bit_rate")] string? BitRate
);
