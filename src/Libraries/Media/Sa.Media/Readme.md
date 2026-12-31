# Sa.Media

[Русский](Readme-ru.md)

Async, memory-efficient WAV reader for .NET 10+. Designed for Native AOT compatibility with zero allocations on hot paths. Includes a stereo cross-feed suppression pipeline (`Sa.Media.Echo`) for separating closely miked sources.

Open a WAV file and check the sample rate and channel count before reading samples.

## Installation

```bash
dotnet add package Sa.Media
```

## Quick Start

### Read header

```csharp
using Sa.Media;

var ct = CancellationToken.None;
await using var reader = AsyncWavReader.CreateFromFile("test.wav");

var header = await reader.GetHeaderAsync(ct);
Console.WriteLine($"{header.NumChannels}ch @ {header.SampleRate}Hz, " +
    $"{header.BitsPerSample}-bit {header.AudioFormat}, {header.GetDuration()}");
```

`Create(Stream)` leaves the caller's stream open; `CreateFromFile` owns the `FileStream` and closes it.

### Read samples per channel in batches

```csharp
await using var reader = AsyncWavReader.CreateFromFile("test.wav");

await foreach (AudioChunk chunk in reader.ReadChannelChunksAsync(
    channel: 0,          // 0-based
    samplesPerBatch: 4096,
    cancellationToken: ct))
{
    // chunk.Samples  — samples of one channel, `samplesPerBatch * bytesPerSample` bytes
    // chunk.Position — byte offset of the first sample from the start of the `data` chunk
    // chunk.IsEof    — true for the last chunk (may be shorter than samplesPerBatch)
}
```

Each chunk is produced from whole frames, so `Position` is always frame-aligned and the
enumerator ends where the `data` chunk ends — trailing chunks are never read as audio.

The channel enumerator reads the pipe strictly sequentially: enumerating channel 0 and
channel 1 at the same time on one reader is not supported. Open the file twice (as the
Echo pipeline does) if you need both channels.

### Read in another encoding

```csharp
await foreach (AudioChunk chunk in reader.ReadChannelChunksAsync(
    channel: 1,
    samplesPerBatch: 1024,
    format: AudioEncoding.Pcm24BitSigned,   // default: Pcm16BitSigned
    cancellationToken: ct))
{
    // Raw 24-bit little-endian PCM, 3 bytes per sample.
}
```

Source `PCM16` → target `PCM16` is a straight copy. Every other pair is converted through
the normalized value `[-1.0, 1.0]`; integer targets clamp (NaN becomes silence), IEEE-float
targets keep values above ±1.0 as-is.

### Buffer ownership

`AudioChunk.Samples` points at a **pooled** buffer owned by the enumeration:

- it is valid until the next `MoveNextAsync()` (and until the enumeration finishes);
- copy it if it must outlive the current iteration;
- breaking out of `await foreach` returns the buffer to the pool.

### Byte offsets for a time range

The reader always streams the whole `data` chunk from its beginning; it does not seek.
`WavHeader.CalculateCutOffsets` gives the byte offsets of a `TimeRange` inside the file,
so a caller that does its own I/O can cut precisely on frame boundaries:

```csharp
WavHeader header = await reader.GetHeaderAsync(ct);

// [start, end) byte offsets of seconds 5–15, aligned to whole frames and clamped
// to the audio data (works for streamed recordings when fileSize is supplied).
(long from, long to) = header.CalculateCutOffsets(TimeRange.Seconds(5, 15), fileSize);
```

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Media/Sa.Media)

- [Supported formats and echo suppression](Audio.md)
- [WAV API and buffer management](Reference.md)

## License

MIT

## Dependency injection

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo;

services.AddSaEcho(b => b.FromConfiguration("Media:Echo").Configure(o => o.MaskFloor = 0.02))
    .AddKeyedSaEcho("call", b => b.FromConfiguration("Media:CallEcho"));
```

Inject `EchoSeparator` or `[FromKeyedServices("call")] EchoSeparator` and pass paths to
`ExecuteAsync`. Each singleton snapshots its validated settings on first resolution.
Use `Options` for standard Microsoft options configuration. For mono conversations,
see the [AddSaOnixSpeakers and AddKeyedSaOnixSpeakers example](https://github.com/dundich/Sa/blob/main/src/Samples/SpeakerSplit/Readme.md).

## Two speakers in a mono WAV

For voices with distinct pitch ranges, [FFT](https://github.com/dundich/Sa/blob/main/src/Libraries/Media/Sa.Media/Speakers/Fft/Readme.md)
uses C# signal processing on the CPU. It requires no trained weights or inference runtime.
Use `AddSaFft()` or `AddKeyedSaFft("phone")` from `Sa.Media.Speakers.Fft`
for configurable profiles. The default configuration section is `Sa:Media:Speakers:Fft`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;

using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "low.wav", "high.wav", ct);
```

Onix implements the same `ISpeakerSeparator` and processes mono WAV files from 4 to 384 kHz in blocks.
To use it alongside FFT, register it under a distinct key with `AddKeyedSaOnixSpeakers("model")`.
The package depends on Microsoft.ML.OnnxRuntime. The [SpeakerSplit sample](https://github.com/dundich/Sa/tree/main/src/Samples/SpeakerSplit)
includes a model download script.
The [speaker separation guide (Russian)](https://github.com/dundich/Sa/blob/main/src/Libraries/Media/Sa.Media/Speakers/Readme.md)
covers model selection, CLI options, CPU and disk usage, and C# examples.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Onix;

using var provider = new ServiceCollection().AddSaOnixSpeakers().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "first.wav", "second.wav", ct);
await separator.SeparateAsync(inputStream, firstStream, secondStream, ct);
```

Both tracks are IEEE Float64 WAV files with the original duration. Existing files
are preserved. Speaker order is arbitrary. Each speaker needs solo speech.
Short turns may be misassigned and overlapping speech can have artifacts.

The stream overload leaves streams open and spools non-seekable input to disk.
Rendering starts after whole-call analysis. Memory includes bounded audio windows
plus voice vectors and activity labels proportional to duration. Output retains
the input sample rate. During overlap, frequencies above 4 kHz are shared equally.
