# Sa.Media.FFmpeg

[Русский](Readme-ru.md)

Cross-platform .NET wrapper for FFmpeg (Windows x64, Linux x64) with **bundled fully static binaries** — works out of the box, no system-wide FFmpeg and no codec libraries required. Simplifies audio processing: metadata extraction, format conversion, channel split/join, and DI integration.

For a first conversion, put `input.mp3` in the working directory. Check its duration first, then open the output WAV.

## Installation

```bash
dotnet add package Sa.Media.FFmpeg
```

## Quick start

```csharp
using Sa.Media.FFmpeg;

var client = FFmpegClient.Create();
var metadata = await client.Probe.GetAudioInfoAsync("input.mp3");
Console.WriteLine($"{metadata.Duration} · {metadata.CodecName} · {metadata.SampleRate} Hz");

var result = await client.Encoder.ConvertFileAsync(
    "input.mp3", "output.wav", new AudioConversionOptions { Channels = 1 });
Console.WriteLine($"{result.OutputPath} · {result.BytesWritten} B · {result.Elapsed}");
```

Reuse the client. Each service is created on first use. File conversion returns the absolute
output path and captured diagnostics in `StandardError`. The default is 16 kHz PCM S16 LE WAV.
Use `new AudioConversionOptions { SampleRate = null }` to keep the source rate.

Use `ConvertFileToStreamAsync` or `ConvertStreamAsync` with a destination stream or callback.
For atomic file output from a stream use `ConvertStreamToFileAsync`.
See [examples and stream ownership](Conversion.md#stream-conversion).

## Dependency injection

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.FFmpeg;

services.AddSaFFmpeg(b => b.Configure(o =>
{
    o.WritableDirectory = "audio";
    o.TimeoutSeconds = 90;
}));
```

Inject `IFFmpegExecutor`, `IFFprobeExecutor`, `IPcmS16LeChannelManipulator` or `FFmpegClient`.
The client shares those singletons. For multiple profiles, register
[keyed clients](Registration.md#keyed-clients) with `AddKeyedSaFFmpeg`.
Each profile has its own settings and queues.

## Availability check

```csharp
var status = await client.CheckAvailabilityAsync();
Console.WriteLine($"FFmpeg {status.FFmpeg.Version} · FFprobe {status.FFprobe.Version}");
```

`status.IsAvailable` means both tools started and identified themselves. For conversion alone
check `status.FFmpeg.IsAvailable`. Each tool reports failures in its own `Error` property.
See [deadlines and failures](Registration.md#availability-check).

## Process limits

Each client allows 4 FFmpeg and 8 FFprobe commands concurrently by default.
Each queue accepts 64 waiting commands for up to 30 seconds. See
[limits and overload handling](Registration.md#process-limits-and-queues).
If cleanup still has pending tasks after two seconds, event 2102 warns about the delay.

## Recording integrity

File and stream conversions, split and join default to `DecodingErrorPolicy.Strict`.
They reject empty output and FFmpeg errors, even when the process exits successfully.
To recover playable audio from a damaged recording, explicitly set
`DecodingErrorPolicy = DecodingErrorPolicy.BestEffort`. The result may be incomplete.
Use this mode with a separate destination. It still rejects empty output.

`JoinAsync` now pads the shorter channel with silence. Set `ChannelOptions.LengthPolicy` to
`ChannelLengthPolicy.RequireEqual` to reject a mismatch or `ChannelLengthPolicy.TrimToShortest`
to keep only the overlap.

## Cancellation and timeouts

Pass `cancellationToken` to cancel a command and `AudioConversionOptions.Timeout` to override the five-minute default.
Caller cancellation raises `OperationCanceledException` with the original token. Expiry raises
`ProcessTimeoutException`. A positive `SplitAsync` timeout covers probing and conversion together.

On failure the library requests termination of the process tree and waits for stream operations.
Keep the input stream open until the call completes and use the token supplied to `onOutput`.

## File output and failures

File conversions, split and join write temporary files beside the destination. After a successful
exit the library validates each output and publishes it with an atomic move. Cancellation or an
encoder error before publication leaves the previous file intact. With `overwrite: false`, a
competing file causes an `IOException`. Stereo split publishes one channel at a time and attempts
to roll back the first if the second fails. Raw commands and stream callbacks own their output.

Catch `ProcessExecutionException` for command and validation failures. Its subtype
`ProcessExecutionResultException` carries a non-zero exit code and `Result.StandardError`.
A zero exit with unusable output raises `OutputValidationException`.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Media/Sa.Media.FFmpeg)

- [Split, join and stream audio](Conversion.md)
- [Configure DI and choose binaries](Registration.md)
- [API, result types and errors](Reference.md)

## License

MIT
