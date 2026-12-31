# Sa.Media.Echo

[← Sa.Media](../Readme.md) · [Русский](Readme-ru.md)

[IEchoSeparator](IEchoSeparator.cs) reduces leakage between two microphones.
It reads a stereo WAV and writes one stereo PCM16 WAV at the original sample rate.
For mono recordings see [Speakers](../Speakers/Readme-en.md).

## Files and streams

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo;

using var provider = new ServiceCollection()
    .AddSaEcho()
    .AddKeyedSaEcho("voice", o => o.Processing = EchoProcessingMode.Aggressive)
    .BuildServiceProvider();

var echo = provider.GetRequiredService<IEchoSeparator>();
await echo.SeparateAsync("recording.wav", "clean.wav", ct);

var voice = provider.GetRequiredKeyedService<IEchoSeparator>("voice");
await voice.SeparateAsync(inputStream, outputStream, ct);
```

- Use distinct paths. An existing output file is overwritten. Pass `null` for the
  output path to write a sibling ending in `_linear.wav` or `_aggressive.wav`.
- Use distinct streams. Reading and writing start at the current positions and leave both streams open.
  A non-seekable input is spooled to a temporary file for repeated passes.
  Output needs no seeking. Discard partial output on failure.
- `AddSaEcho(o => o.MaskFloor = 0.02, sectionPath: "Media:Echo")` binds the section
  from the registered `IConfiguration` before applying code overrides.
  Each profile snapshots its own settings when its singleton is created.

## Migrating from 0.22

Replace `CrossFeedSeparator.ExecuteAsync` with `SeparateAsync` on an injected
`IEchoSeparator`. Pass the paths from `AudioSeparationOptions` to the method and set
the other parameters on [EchoOptions](EchoOptions.cs) during registration.
Select the strategy with [EchoProcessingMode](EchoProcessingMode.cs).

## Cross-feed suppression (`Sa.Media.Echo`)

Separates a stereo recording of two closely miked speakers/microphones into two
near-separate tracks. The algorithm estimates the acoustic cross-talk between channels
(`y_L = x_L + β·x_R`, `y_R = x_R + α·x_L`) and inverts the model.

Supports two strategies:

- **Linear** — cross-talk cancellation only (fast, low memory). Three implementations:
  in-memory, streaming with an exact peak pass, streaming with a fast peak bound.
- **Aggressive** — cross-talk cancellation plus per-frequency spectral masking for sharper
  separation (higher CPU and memory: the whole recording is loaded, up to ~100 M frames).
