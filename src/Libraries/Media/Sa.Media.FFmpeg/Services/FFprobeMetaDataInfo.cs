using System.Text.Json.Serialization;

namespace Sa.Media.FFmpeg.Services;

[JsonSerializable(typeof(FFprobeMetaDataInfo))]
internal partial class FFmpegJsonSerializerContext : JsonSerializerContext { }

internal sealed record FFprobeMetaDataInfo(
    [property: JsonPropertyName("format")] FFprobeFormat? Format
);

internal sealed record FFprobeFormat(
    [property: JsonPropertyName("duration")] string? Duration,
    [property: JsonPropertyName("format_name")] string? FormatName,
    [property: JsonPropertyName("bit_rate")] string? BitRate,
    [property: JsonPropertyName("size")] string? Size
);
