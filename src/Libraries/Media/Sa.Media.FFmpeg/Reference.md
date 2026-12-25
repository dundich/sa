# API, result types and errors

[← Sa.Media.FFmpeg](Readme.md) · [Русский](Reference-ru.md)

## Migrating from 0.22

Version 0.23 replaces the old API. Update registrations, injected types and calls together.

| Previous API | Replacement |
|---|---|
| `AddSaFFMpeg`, `FFMpegOptions` | `AddSaFFmpeg`, `FFmpegOptions` |
| Static `Default` properties and `IFFMpegExecutorFactory` | Inject services or reuse `FFmpegClient.Create(options)` |
| `IFFMpegExecutor.ConvertTo…Async` | `IFFmpegExecutor.ConvertFileAsync` or `ConvertStreamAsync` with `AudioConversionOptions` |
| `IFFProbeExecutor.GetMetaInfoAsync`, `GetFileMetadataAsync`, `GetStreamMetadataAsync`, `GetChannelsAndSampleRateAsync` | `IFFprobeExecutor.GetAudioInfoAsync` |
| `MediaMetadata.Size`, `double? Duration` | `AudioInfo.SizeBytes`, `TimeSpan? Duration` |
| `Sa.Media.FFmpeg.Services.Process…` | `Sa.Media.FFmpeg.Process…` |
| Positional split and join settings | `SplitOptions` for split and `ChannelOptions` for join |
| `Executor` property | `Raw` on the encoder or probe |

## Audio conversion

```csharp
var client = FFmpegClient.Create();
var options = new AudioConversionOptions(AudioOutputFormat.WavF32Le)
{
    SampleRate = 48000,
    Channels = 2,
    Timeout = TimeSpan.FromSeconds(30)
};
FileConversionResult file = await client.Encoder.ConvertFileAsync("a.mp3", "a.wav", options);
var (channels, rate) = await client.Probe.GetAudioInfoAsync(file.OutputPath);
```

| Source → destination | Method | Result |
|---|---|---|
| File → file | `ConvertFileAsync` | `FileConversionResult` |
| Stream → file | `ConvertStreamToFileAsync` | `FileConversionResult` |
| File → stream or callback | `ConvertFileToStreamAsync` | `ConversionResult` |
| Stream → stream or callback | `ConvertStreamAsync` | `ConversionResult` |

`ConversionResult` includes the requested `Format`, encoded `BytesWritten` including headers,
`Elapsed` including queue wait and output handling, and the `StandardError` tail.
The byte count measures callback reads or the validated file before publication.
The derived `FileConversionResult` adds an absolute `OutputPath`. Use `overwrite: false`
for create-only mode. Sample rate and channel count must be positive or null.
Null omits the corresponding FFmpeg flag. Inspect the encoder with `GetVersionAsync`,
`GetFormatsAsync` and `GetCodecsAsync`.

| AudioOutputFormat | Container | Default rate |
|---|---|---|
| `WavS16Le`, `WavS32Le`, `WavF32Le` | WAV | 16000 Hz |
| `RawS16Le`, `RawF32Le` | PCM | 16000 Hz |
| `Mp3` | MP3, 128 kbps | 16000 Hz |
| `OggVorbis`, `OggOpus` | Ogg | null |

## Raw commands

```csharp
var result = await client.Probe.Raw.ExecuteAsync(
    ["-v", "error", "-show_format", "file with spaces.wav"],
    throwOnError: true);
Console.WriteLine(result.StandardOutput);
```

Pass one unquoted argument per item to `ExecuteAsync` and `ExecuteStdOutAsync`.
For a fully assembled command line use `ExecuteCommandAsync` or `ExecuteStreamCommandAsync`.
Only pass trusted command lines. The raw executor provides `ExecutablePath` and `DefaultTimeout`.

## Domain Types

### AudioInfo

```csharp
AudioInfo info = await client.Probe.GetAudioInfoAsync("input.wav", cancellationToken: ct);
using var source = File.OpenRead("input.wav");
AudioInfo streamed = await client.Probe.GetAudioInfoAsync(source, "wav", cancellationToken: ct);
```

One FFprobe invocation selects the first audio stream (`a:0`) and reads the container.
`Channels`, `SampleRate` (Hz), `CodecName`, `SampleFormat` and `BitsPerSample` describe the audio.
`Duration` and `BitRate` (bits per second) fall back to container values when unavailable
on the stream. `FormatName` and `SizeBytes` describe the container. Unknown values are null,
especially duration and size on pipes. Missing audio is an error.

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

A positive `SplitOptions.Timeout` replaces both executors’ defaults and sets a single
deadline for probing and encoding. Zero or `Timeout.InfiniteTimeSpan` disables both timers.
Null retains each executor’s own default. The caller’s cancellation token always applies.

`GetAudioInfoAsync` now takes an optional `TimeSpan? timeout` before the token.
Use `GetAudioInfoAsync(path, cancellationToken: ct)` for the default timeout.
Built-in file operations resolve local inputs to absolute paths, including names starting with
a dash. Raw commands pass the arguments you provide.

Captured stderr keeps the last 65,536 UTF-16 code units at most, including a truncation marker.
This limit also applies to a single line without a newline. Stream stdout is delivered directly
to the callback.

Caller cancellation preserves the supplied token on `OperationCanceledException`. An expired timer
raises `ProcessTimeoutException`. Independent cancellation inside `onOutput` retains its own token.
See [Stream ownership and cancellation](Conversion.md#stream-ownership-and-cancellation).

## Exceptions

| Exception | Namespace | When thrown |
|-----------|-----------|------------|
| `ProcessExecutionException` | `Sa.Media.FFmpeg` | Base for process and validation failures |
| `OutputValidationException` | `Sa.Media.FFmpeg` | Exit zero with invalid output, missing audio, invalid JSON, unread stdout, strict diagnostics or unequal lengths under `RequireEqual` |
| `ProcessExecutionResultException` | `Sa.Media.FFmpeg` | Non-zero exit for file or stream. Includes `ExitCode`, `CommandLine` and `Result.StandardError` |
| `ProcessStartException` | `Sa.Media.FFmpeg` | Process could not start |
| `ProcessQueueFullException` | `Sa.Media.FFmpeg` | No free slot or waiting place |
| `ProcessQueueTimeoutException` | `Sa.Media.FFmpeg` | Wait for a process slot expired |
| `ProcessTimeoutException` | `Sa.Media.FFmpeg` | Deadline expired |
| `OperationCanceledException` | `System` | Caller or callback cancellation |
| `FileNotFoundException` | `System.IO` | Missing input file |
| `IOException` | `System.IO` | Destination conflict, file I/O or rollback failure |

For separate handling, catch `ProcessExecutionResultException` before its base class.
Stream stdout goes to the callback and is not retained in the exception. If FFprobe fails
and also prints malformed JSON, its non-zero exit takes precedence. Raw
`IFFRawExecutor.ExecuteAsync` returns the exit code by default. Set `throwOnError: true`
to opt into exceptions. See [File publication](Conversion.md#file-publication).
