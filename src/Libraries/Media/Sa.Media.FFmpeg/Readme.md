# Sa.Media.FFmpeg

[Русский](Readme-ru.md)

Cross-platform .NET wrapper for FFmpeg (Windows x64, Linux x64) with **bundled fully static binaries** — works out of the box, no system-wide FFmpeg and no codec libraries required. Simplifies audio processing: metadata extraction, format conversion, channel split/join, and DI integration.

For a first conversion, put `input.mp3` in the working directory. Check its duration first, then open the output WAV.

## Installation

```bash
dotnet add package Sa.Media.FFmpeg
```

## Quick Start

### Default instances (no setup required)

```csharp
using Sa.Media.FFmpeg;

// Metadata extraction
var meta = await IFFProbeExecutor.Default.GetMetaInfoAsync("input.mp3");
Console.WriteLine($"Duration: {meta.Duration}s, Format: {meta.FormatName}");

// Get channels and sample rate separately
var (channels, sampleRate) = await IFFProbeExecutor.Default.GetChannelsAndSampleRateAsync("input.mp3");

// Audio conversion
await IFFMpegExecutor.Default.ConvertToPcmS16LeAsync(
    "input.mp3",
    "output.wav",
    outputSampleRate: 16000,
    outputChannelCount: 1);

// PCM S32 LE WAV conversion
await IFFMpegExecutor.Default.ConvertToPcmS32LeAsync(
    "input.mp3",
    "output_s32le.wav",
    outputSampleRate: 48000,
    outputChannelCount: 2);

// PCM F32 LE WAV conversion (float samples with WAV header)
await IFFMpegExecutor.Default.ConvertToPcmF32LeAsync(
    "input.mp3",
    "output_f32le.wav",
    outputSampleRate: 48000,
    outputChannelCount: 2);

// Raw float32 LE binary
await IFFMpegExecutor.Default.ConvertToPcmF32LeRawAsync(
    "input.mp3",
    "output_raw.f32le",
    outputSampleRate: 48000,
    outputChannelCount: 2);

// Raw PCM S16 LE binary (no WAV header)
await IFFMpegExecutor.Default.ConvertToPcmS16LeRawAsync(
    "input.mp3",
    "output_raw.s16le",
    outputSampleRate: 16000,
    outputChannelCount: 1);

// Convert preserving original sample rate and channels
await IFFMpegExecutor.Default.ConvertToPcmS16LePreservingFormatAsync(
    "input.mp3",
    "output_preserved.wav");

// MP3 conversion
await IFFMpegExecutor.Default.ConvertToMp3Async("input.wav", "output.mp3");

// OGG Vorbis conversion
await IFFMpegExecutor.Default.ConvertToOggAsync("input.wav", "output.ogg", isLibopus: false);

// OGG Opus conversion
await IFFMpegExecutor.Default.ConvertToOggAsync("input.wav", "output.opus", isLibopus: true);

// Get supported formats/codecs
var formats = await IFFMpegExecutor.Default.GetFormatsAsync();
var codecs  = await IFFMpegExecutor.Default.GetCodecsAsync();

// FFmpeg version
var version = await IFFMpegExecutor.Default.GetVersionAsync();
```

## Cancellation and timeouts

Pass `cancellationToken` to cancel a command and `timeout` to override the five-minute default.
Caller cancellation raises `OperationCanceledException` with the original token. Expiry raises
`ProcessTimeoutException`. A positive `SplitAsync` timeout covers probing and conversion together.

On failure the library requests termination of the process tree and waits for stream operations.
Keep the input stream open until the call completes and use the token supplied to `onOutput`.

## File output and failures

File conversions, split and join write temporary files beside the destination. After a successful
exit the library validates each output and publishes it with an atomic move. Cancellation or an
encoder error before publication leaves the previous file intact. With `isOverwrite: false`, a
competing file causes an `IOException`. Stereo split publishes one channel at a time and attempts
to roll back the first if the second fails. Raw commands and stream callbacks own their output.

Catch `ProcessExecutionException` for command and validation failures. Its subtype
`ProcessExecutionResultException` carries a non-zero exit code and `Result.StandardError`.
An exit code of zero on the exception means the result failed validation.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Media/Sa.Media.FFmpeg)

- [Split, join and stream audio](Conversion.md)
- [Configure DI and choose binaries](Registration.md)
- [API, result types and errors](Reference.md)

## License

MIT
