# Supported formats and echo suppression

[← Sa.Media](Readme.md) · [Русский](Audio-ru.md)

## Features

- **Fully asynchronous** — `PipeReader`-based streaming, no blocking I/O
- **Memory efficient** — `ArrayPool` buffer reuse, one rented buffer per enumeration
- **Multi-format input** — PCM 8/16/24/32-bit, IEEE Float 32/64-bit, `WAVE_FORMAT_EXTENSIBLE`
- **Any target encoding** — `AudioEncoding.Pcm8/16/24/32`, `IeeeFloat32/64`; PCM16→PCM16 is copied straight through, everything else goes via normalized `[-1.0, 1.0]`
- **Chunk-aware** — `JUNK`, `LIST`, `bext` and any other chunk before `data` is skipped, including zero-size ones
- **Stream-safe** — a partial frame at a buffer boundary can never spin `PipeReader`; the tail is dropped
- **Streaming recordings** — `data` size `0xFFFFFFFF` is resolved from the file length when the stream is seekable
- **Cross-feed suppression** — stereo separation pipeline in `Sa.Media.Echo`

## Cross-feed suppression (`Sa.Media.Echo`)

Separates a stereo recording of two closely miked speakers/microphones into two
near-separate tracks. The algorithm estimates the acoustic cross-talk between channels
(`y_L = x_L + β·x_R`, `y_R = x_R + α·x_L`) and inverts the model.

Supports two strategies:

- **Linear** — cross-talk cancellation only (fast, low memory). Three implementations:
  in-memory, streaming with an exact peak pass, streaming with a fast peak bound.
- **Aggressive** — cross-talk cancellation plus per-frequency spectral masking for sharper
  separation (higher CPU and memory: the whole recording is loaded, up to ~100 M frames).

```csharp
using Sa.Media.Echo;

// Automatic mode for the linear path: in-memory for short clips, streaming for long ones.
await CrossFeedSeparator.ExecuteAsync(new AudioSeparationOptions(
    InputPath: "recording.wav",
    OutputPath: "separated.wav"), CancellationToken.None);

// Aggressive mode with spectral masking
await CrossFeedSeparator.ExecuteAsync(new AudioSeparationOptions(
    InputPath: "recording.wav",
    OutputPath: "separated_aggressive.wav",
    Processing: CrossFeedSeparator.ProcessingMode.Aggressive,
    DominanceThresholdDb: 6.0,   // dB threshold for single-speaker regions
    SpectralMaskPower: 4.0,      // spectral mask sharpening exponent
    MaskFloor: 0.01),            // minimum mask floor [0, 1]
    CancellationToken.None);
```

- Input must be a **2-channel (stereo)** WAV; anything else throws `InvalidOperationException`.
- Output is 16-bit PCM WAV, peak-normalized to 0.98.
- When `OutputPath` is omitted the result is written next to the input as
  `<name>_linear.wav` / `<name>_aggressive.wav`.
- `OutputPath` **must not point at the input file**: the streaming modes create the output
  before the input is fully read, so `ArgumentException` is thrown instead of truncating
  the recording.
- The linear path picks the mode from the input size: up to 32 M frames (~12 minutes at
  44.1 kHz) are processed in memory.

## Supported Formats

| Format | Read | Write |
|--------|------|-------|
| PCM 8-bit (unsigned) | ✅ | ✅ |
| PCM 16-bit (signed) | ✅ | ✅ |
| PCM 24-bit (signed) | ✅ | ✅ |
| PCM 32-bit (signed) | ✅ | ✅ |
| IEEE Float 32-bit | ✅ | ✅ |
| IEEE Float 64-bit | ✅ | ✅ |

Mono and stereo (up to 6 channels) are accepted. `WAVE_FORMAT_EXTENSIBLE` is read when its
`SubFormat` is PCM or IEEE float. Unknown chunks (`JUNK`, `LIST`, `bext`, …) between `fmt `
and `data` are skipped — including zero-size ones — and a missing `fmt ` chunk is reported
as `InvalidDataException` instead of being misread as data.

The Echo pipeline reads any of the formats above and always writes 16-bit PCM.
