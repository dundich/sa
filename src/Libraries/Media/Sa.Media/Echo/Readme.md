# Sa.Media.Echo

[← Sa.Media](../Readme.md) · [Русский](Readme-ru.md)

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
Use `Options` for standard Microsoft options configuration.

## Echo types (`Sa.Media.Echo`)

| Type | Description |
|------|-------------|
| `CrossFeedSeparator` | Stereo cross-feed suppression pipeline (entry point) |
| `CrossFeedSeparator.ProcessingMode` | Enum: `Auto`, `MaximumSpeed`, `MinimumMemory`, `MinimumMemoryFastNormalize`, `Aggressive` |
| `AudioSeparationOptions` | Record: `InputPath`, `OutputPath`, `Processing`, `DominanceThresholdDb`, `SpectralMaskPower`, `MaskFloor` |
