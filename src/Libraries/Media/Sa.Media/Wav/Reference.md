# WAV API and buffer management

[← WAV](Readme.md) · [Русский](Reference-ru.md)

## Public API Reference

### Core types

| Type | Description |
|------|-------------|
| `AsyncWavReader` | Main async WAV reader — create from `Stream` or file path |
| `WavHeader` | Parsed RIFF/WAV header with computed properties (`IsPcm`, `IsStereo`, `GetDuration()`, …) |
| `AudioChunk` | Record: `(ReadOnlyMemory<byte> Samples, long Position, bool IsEof)` — samples of one channel |
| `AudioEncoding` | Enum: PCM 8/16/24/32, IEEE Float 32/64 |
| `WaveFormatType` | Enum: `Pcm`, `Adpcm`, `IeeeFloat`, `Extensible` |
| `TimeRange` | Record: `(From, To)` with factories `Create`, `Ms`, `Seconds`, `RangeFromDuration`, `Default` |

### Key methods on `AsyncWavReader`

| Method | Returns | Description |
|--------|---------|-------------|
| `Create(Stream, StreamPipeReaderOptions?)` | `AsyncWavReader` | Factory from a stream; the stream stays open (pass `leaveOpen: false` to transfer ownership) |
| `CreateFromFile(string, FileStreamOptions?)` | `AsyncWavReader` | Factory from a file path; the reader owns the `FileStream` |
| `GetHeaderAsync(ct)` | `Task<WavHeader>` | Thread-safe lazy header parsing; not poisoned by the first caller's cancellation |
| `ReadChannelAsync(channel, destination, ct)` | `ValueTask<int>` | Samples written into caller-owned `Memory<float>`, 0 at end of audio |
| `ReadChannelChunksAsync(channel, samplesPerBatch, format, ct)` | `IAsyncEnumerable<AudioChunk>` | Batched samples for a single channel |
| `Dispose()` / `DisposeAsync()` | — | Idempotent; completes the `PipeReader` and disposes the owned file |

### `WavHeader`

| Member | Description |
|--------|-------------|
| `Validate()` | Throws `NotSupportedException`/`InvalidDataException` for formats or field combinations the reader cannot handle |
| `GetDurationInSeconds(long? fileSize)` / `GetDuration()` | Duration; for streamed recordings pass the file length, otherwise `0` |
| `GetBytesPerSample()` / `SampleSize` | Bytes per single-channel sample (`BitsPerSample / 8`, `BlockAlign / NumChannels`) |
| `BlockAlign` / `GetBytesPerSecond()` | Bytes per frame / bytes per second |
| `IsPcm`, `IsIeeeFloat`, `IsFloat`, `IsIntegerPcm`, `IsExtensible` | Sample format, with `WAVE_FORMAT_EXTENSIBLE` sub-format resolved |
| `IsMono`, `IsStereo`, `NumChannels`, `SampleRate`, `BitsPerSample` | Layout |
| `HasDataSize`, `DataSize`, `DataOffset` | `data` chunk; `HasDataSize == false` for streamed recordings |
| `CalculateCutOffsets(range, fileSize, alignToFrames)` | `(long cutFrom, long cutTo)` byte offsets of a `TimeRange` |
| `GetNormalizedConverter()` | `Func<ReadOnlySpan<byte>, double>` mapping a raw sample to `[-1.0, 1.0]` |
| `ToString()` | Human-readable multi-line summary |

### `TimeRange` helpers

| Method | Description |
|--------|-------------|
| `TimeRange.Create(from, to)` | From/to `TimeSpan` bounds |
| `TimeRange.Ms(from, to)` | Millisecond bounds; `long.MaxValue` means open-ended |
| `TimeRange.Seconds(from, to)` | Double-second bounds; `to` omitted means open-ended |
| `TimeRange.RangeFromDuration(from, duration)` | From start + duration |
| `TimeRange.Default` | `[0, ∞)` |
| `range.Contains(time)` | Inclusive containment (by `TimeSpan`, `long` or `double` ms) |
| `Span<TimeRange>.Sort()` | Sort in place by `From` |
| `ranges.Merge(thresholdMs)` | Merge ranges closer than the threshold |
| `TimeRangeExtensions.ExpandTimeRanges(chunks, thresholdMs, gapMs)` | Merge and stretch neighbouring ranges, preserving the chunk layout |

## Performance Notes

- `ReadChannelAsync` writes directly into the caller's buffer. `ReadChannelChunksAsync` rents one output array per enumeration.
- Contiguous frames are processed in blocks. Only frames split between segments require a stack buffer.
- Contiguous PCM16 samples are converted to Float32 using SIMD when supported.
- All internal awaits use `ConfigureAwait(false)` — safe in any synchronization context.
- The reader never seeks: for trim-style access, compute offsets with `CalculateCutOffsets` and cut in your own I/O.
