# Sa.Media · WAV

[← Sa.Media](../Readme.md) · [Русский](Readme-ru.md)

Read WAV files asynchronously on .NET 10+. The public types are in the `Sa.Media` namespace.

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

### Read blocks for speech recognition

`ReadChannelAsync` fills caller-owned `Memory<float>` with samples from one zero-based channel.
This example sends 100 ms blocks at 16 kHz. Choose the block size and rate your model expects.

```csharp
using Sa.Media;

static async Task RecognizeAsync(Stream wav, Func<ReadOnlyMemory<float>, CancellationToken, Task> accept,
    CancellationToken ct)
{
    await using var reader = AsyncWavReader.Create(wav);
    var header = await reader.GetHeaderAsync(ct);
    if (header.SampleRate != 16_000)
        throw new NotSupportedException("This recognizer expects 16 kHz audio.");

    var samples = new float[1600];
    int count;
    while ((count = await reader.ReadChannelAsync(0, samples, ct)) > 0)
        await accept(samples.AsMemory(0, count), ct);
}
```

The return value is the number of samples written. The final block can be short.
Zero means end of audio. Pass a nonempty buffer and finish consuming the written slice
before reusing it. For overlapping windows, pass a slice for just the new samples.
The reader selects one channel at the source rate without resampling or mixing.
PCM is normalized. IEEE float values are not clipped to ±1.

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

All read methods on one reader share a position in `data`. Finish one read before
starting the next. Use separate readers for independent channel passes.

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

- [Supported formats](Audio.md)
- [WAV API and buffer management](Reference.md)
