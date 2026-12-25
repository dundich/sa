# API, result types and errors

[← Sa.Media.FFmpeg](Readme.md) · [Русский](Reference-ru.md)

## Features

- 🎵 **Metadata extraction** — duration, bitrate, format, size via `ffprobe`
- 🔊 **Audio conversion** — PCM S16 LE WAV, PCM S32 LE WAV, raw PCM S16 LE/F32 LE binary, MP3, OGG Vorbis/Opus
- 🎛️ **Channel manipulation** — split stereo to mono files, join two monos into stereo (via DI)
- 📦 **Bundled FFmpeg binaries** — fully static builds for `win-x64` and `linux-x64`, extracted into the app's output directory at build time (no system install, no shared-library dependencies)
- 💉 **DI support** — standard `IServiceCollection` integration with options configuration
- ⚡ **Streaming I/O** — pipe audio directly from streams without intermediate files

## Public API Reference

### IFFMpegExecutor

| Property/Method | Returns | Description |
|-----------------|---------|-------------|
| `Default` | `IFFMpegExecutor` | Static default instance (uses bundled binary) |
| `Executor` | `IFFRawExecutor` | Underlying raw process executor |
| `GetVersionAsync()` | `Task<string>` | FFmpeg version string |
| `GetFormatsAsync()` | `Task<string>` | All supported formats |
| `GetCodecsAsync()` | `Task<string>` | All supported codecs |
| `ConvertToPcmS16LeAsync(file, file, ...)` | `Task<string>` | Convert to WAV file (PCM S16 LE) |
| `ConvertToPcmS16LeAsync(stream, func, ...)` | `Task` | Stream-based conversion |
| `ConvertToPcmS16LePreservingFormatAsync(file, file, ...)` | `Task<string>` | Convert preserving original format |
| `ConvertToPcmS16LeRawAsync(file, file, ...)` | `Task<string>` | Convert to raw s16le binary file |
| `ConvertToPcmS16LeRawAsync(stream, func, ...)` | `Task` | Stream-based raw s16le conversion |
| `ConvertToPcmS32LeAsync(file, file, ...)` | `Task<string>` | Convert to WAV file (PCM S32 LE) |
| `ConvertToPcmF32LeAsync(file, file, ...)` | `Task<string>` | Convert to WAV file (PCM F32 LE) |
| `ConvertToPcmF32LeRawAsync(file, file, ...)` | `Task<string>` | Convert to raw f32le binary file |
| `ConvertToPcmF32LeRawAsync(stream, func, ...)` | `Task` | Stream-based raw f32le conversion |
| `ConvertToMp3Async(file, file, ...)` | `Task<string>` | Convert to MP3 |
| `ConvertToOggAsync(file, file, ...)` | `Task<string>` | Convert to OGG (Vorbis or Opus) |

### IFFProbeExecutor

| Property/Method | Returns | Description |
|-----------------|---------|-------------|
| `Default` | `IFFProbeExecutor` | Static default instance |
| `Executor` | `IFFRawExecutor` | Underlying raw process executor |
| `GetChannelsAndSampleRateAsync()` | `Task<(int? channels, int? sampleRate)>` | Raw channel/sample-rate pair |
| `GetMetaInfoAsync(file)` | `Task<MediaMetadata>` | Full metadata from file path |
| `GetMetaInfoAsync(stream, format)` | `Task<MediaMetadata>` | Full metadata from stream |

### IPcmS16LeChannelManipulator

| Method | Returns | Description |
|--------|---------|-------------|
| `SplitAsync(input, output, ...)` | `Task<IReadOnlyList<string>>` | Split stereo → separate mono WAVs (naming: `{base}_channel_{N}.{ext}`); a bare output name is resolved against `WritableDirectory` and the returned paths are the ones actually written |
| `JoinAsync(left, right, output, ...)` | `Task<string>` | Join two monos → stereo WAV; same output-name resolution as `SplitAsync` |

### IFFRawExecutor

| Property/Method | Returns | Description |
|-----------------|---------|-------------|
| `ExecutablePath` | `string` | Path to the ffmpeg binary |
| `DefaultTimeout` | `TimeSpan` | Default operation timeout |
| `ExecuteAsync(args, ...)` | `Task<ProcessExecutionResult>` | Execute FFmpeg with arguments |
| `ExecuteStdOutAsync(args, stream, func, ...)` | `Task` | Stream stdin/stdout through FFmpeg |

## Domain Types

### MediaMetadata

```csharp
public sealed record MediaMetadata
{
    public double? Duration { get; init; }

    public string? FormatName { get; init; }

    public int? BitRate { get; init; }

    public long? Size { get; init; }

    public static readonly MediaMetadata Empty = new();
}
```

> `Size` is `long?` (bytes): `int` overflowed on files over 2 GB, and ffprobe reported garbage for them.

### ProcessExecutionResult

```csharp
public record ProcessExecutionResult
{
    public int ExitCode { get; init; }

    public string StandardOutput { get; init; } = string.Empty;

    public string StandardError { get; init; } = string.Empty;
}
```

## Cancellation and timeouts

A positive `timeout` on `SplitAsync` covers probing and conversion together. With `timeout: null`
each executor uses its own default. On individual commands, `TimeSpan.Zero` and
`Timeout.InfiniteTimeSpan` disable the command timer. Invalid durations fail before process startup.

Caller cancellation preserves the supplied token on `OperationCanceledException`. An expired timer
raises `ProcessTimeoutException`. Independent cancellation inside `onOutput` retains its own token.
See [Stream ownership and cancellation](Conversion.md#stream-ownership-and-cancellation).

## Exceptions

| Exception | Namespace | When thrown |
|-----------|-----------|------------|
| `ProcessExecutionException` | `Sa.Media.FFmpeg.Services` | Common base. Zero exit code indicates invalid file output, invalid metadata JSON, missing format or missing channel count during split |
| `ProcessExecutionResultException` | `Sa.Media.FFmpeg.Services` | Non-zero exit for file or stream. Includes `ExitCode`, `CommandLine` and `Result.StandardError` |
| `ProcessStartException` | `Sa.Media.FFmpeg.Services` | Process could not start |
| `ProcessTimeoutException` | `Sa.Media.FFmpeg.Services` | Deadline expired |
| `OperationCanceledException` | `System` | Caller or callback cancellation |
| `FileNotFoundException` | `System.IO` | Missing input file |
| `IOException` | `System.IO` | Destination conflict, file I/O or rollback failure |

For separate handling, catch `ProcessExecutionResultException` before its base class.
Stream stdout goes to the callback and is not retained in the exception. If FFprobe fails
and also prints malformed JSON, its non-zero exit takes precedence. Raw
`IFFRawExecutor.ExecuteAsync` returns the exit code by default. Set `throwOnError: true`
to opt into exceptions. See [File publication](Conversion.md#file-publication).
