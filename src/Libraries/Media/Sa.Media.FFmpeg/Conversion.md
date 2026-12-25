# Split, join and stream audio

[← Sa.Media.FFmpeg](Readme.md) · [Русский](Conversion-ru.md)

## Channel split (stereo → mono files)

Resolve via DI (the class is internal):

```csharp
// After calling builder.Services.AddSaFFMpeg(...):
var services = builder.Services.BuildServiceProvider();
var splitter = services.GetRequiredService<IPcmS16LeChannelManipulator>();

var resultFiles = await splitter.SplitAsync(
    inputFileName: "stereo.mp3",
    outputFileName: "output",
    outputSampleRate: 16000,
    isOverwrite: true);

// Produces:
//   output_channel_0.wav  — left channel
//   output_channel_1.wav  — right channel
```

## Channel join (mono → stereo)

```csharp
var merger = services.GetRequiredService<IPcmS16LeChannelManipulator>();

var joined = await merger.JoinAsync(
    leftFileName: "left.wav",
    rightFileName: "right.wav",
    outputFileName: "stereo_output.wav",
    outputSampleRate: 16000);
```

## Streaming conversion (no intermediate files)

```csharp
using Sa.Media;
using Sa.Media.FFmpeg;

await using var inputStream = File.OpenRead("input.mp3");
using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(1));

await IFFMpegExecutor.Default.ConvertToPcmS16LeAsync(
    inputStream,
    inputFormat: "mp3",
    onOutput: async (stream, ct) =>
    {
        await using var reader = AsyncWavReader.Create(stream);
        await foreach (var chunk in reader.ReadChannelChunksAsync(
            channel: 0, samplesPerBatch: 4096, cancellationToken: ct))
        {
            Console.WriteLine(chunk.Samples.Length);
        }
    },
    outputSampleRate: 16000,
    outputChannelCount: 1,
    cancellationToken: cancellation.Token);
```

### Stream ownership and cancellation

The caller owns the input stream. Wait for the operation to finish before reusing or closing it.
The output stream is available only inside `onOutput`. Drain it to EOF and pass its `ct` to
every asynchronous operation.

A source read failure aborts the operation even if FFmpeg has already received part of the file.
When FFprobe exits early, the library stops feeding input and checks the exit code. Callback
failures propagate to the caller. On cancellation, timeout or failure the library requests
termination of the process tree and waits for stream operations to finish. A custom stream or
callback that ignores cancellation can delay completion beyond the timeout. Bytes already
delivered to the callback cannot be rolled back.

## Raw streaming conversion

```csharp
await using var inputStream = File.OpenRead("input.mp3");

await IFFMpegExecutor.Default.ConvertToPcmF32LeRawAsync(
    inputStream,
    inputFormat: "mp3",
    onOutput: async (rawStream, ct) =>
    {
        // Read raw f32le binary — each float is 4 bytes
        var buffer = new byte[4096];
        while (true)
        {
            var read = await rawStream.ReadAsync(buffer, ct);
            if (read == 0) break;
            // Process raw float32 samples...
        }
    },
    outputSampleRate: 48000,
    outputChannelCount: 2);
```

## Stream-based metadata extraction

```csharp
await using var stream = File.OpenRead("input.mp3");

var meta = await IFFProbeExecutor.Default.GetMetaInfoAsync(stream, inputFormat: "mp3");
Console.WriteLine($"Duration: {meta.Duration}s, Bitrate: {meta.BitRate} bps");
```

## Supported Conversions

| Source | Target | Method | Notes |
|--------|--------|--------|-------|
| Any FFmpeg-supported | **PCM S16 LE WAV** | `ConvertToPcmS16LeAsync()` | Custom sample rate (default 16 kHz), channel count |
| Any | **PCM S16 LE WAV** | `ConvertToPcmS16LePreservingFormatAsync()` | Preserves original sample rate & channels |
| Any | **Raw PCM S16 LE binary** | `ConvertToPcmS16LeRawAsync()` | No WAV header, custom sample rate/channels |
| Any | **PCM S32 LE WAV** | `ConvertToPcmS32LeAsync()` | 32-bit signed integer, custom sample rate/channels |
| Any | **PCM F32 LE WAV** | `ConvertToPcmF32LeAsync()` | 32-bit IEEE float, custom sample rate/channels |
| Any | **Raw PCM F32 LE binary** | `ConvertToPcmF32LeRawAsync()` | 32-bit IEEE float, no WAV header |
| Any | **MP3** | `ConvertToMp3Async()` | 16 kHz, 128 kbps, libmp3lame |
| Any | **OGG Vorbis** | `ConvertToOggAsync(isLibopus: false)` | Standard Vorbis codec |
| Any | **OGG Opus** | `ConvertToOggAsync(isLibopus: true)` | Opus codec |
