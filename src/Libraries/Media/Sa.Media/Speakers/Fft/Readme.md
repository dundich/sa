# Sa.Media.Speakers.Fft · Two-speaker separation on CPU

[← Speakers](../Readme.md) · [Русский](Readme-ru.md)

[ISpeakerSeparator](../ISpeakerSeparator.cs) splits a mono recording of two speakers
into two time-aligned WAV files. The FFT implementation in `Sa.Media` estimates both
voices from the conversation itself. It runs locally on CPU without model weights,
ONNX Runtime, dictionaries or reference recordings.

**Best fit.** Choose FFT when the speakers have distinct pitch ranges and each has
some solo speech. Short overlaps are fine. The speaker count is fixed at two.
Listen to the result if the voices sound similar or overlap for much of the recording.
For more complex conversations, see the [ONNX option](../Readme.md).

## Quick start

[Setup.cs](Setup.cs) registers `ISpeakerSeparator`. The container passes
`IOptions<FftOptions>` to the [implementation](Core/AcousticSeparator.cs).
This example uses `Microsoft.Extensions.DependencyInjection` and the default
settings without a configuration file. Pass your cancellation token as `ct`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;

using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "low.wav", "high.wav", ct);
```

## Registration and settings

[FftOptions.cs](FftOptions.cs) defines the defaults and valid ranges.
When `IConfiguration` is available through DI, `AddSaFft()` automatically reads
`Sa:Media:Speakers:Fft`. Each key has its own subsection. For example,
`AddKeyedSaFft("phone")` reads `Sa:Media:Speakers:Fft:phone`.

This `appsettings.json` defines profiles for general and telephone recordings.

```json
{
  "Sa": {
    "Media": {
      "Speakers": {
        "Fft": {
          "GateDepthDb": 40,
          "phone": {
            "MinPitchHz": 80,
            "MaxPitchHz": 320,
            "TimbreWeight": 0.2,
            "SwitchPenalty": 8
          }
        }
      }
    }
  }
}
```

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;

var builder = Host.CreateApplicationBuilder(args);
builder.Services
    .AddSaFft()
    .AddKeyedSaFft("phone", o => o.SwitchPenalty = 6);

using var host = builder.Build();
await host.StartAsync(ct);
var normal = host.Services.GetRequiredService<ISpeakerSeparator>();
var phone = host.Services.GetRequiredKeyedService<ISpeakerSeparator>("phone");
var settings = host.Services.GetRequiredKeyedService<IOptions<FftOptions>>("phone").Value;
await phone.SeparateAsync("call.wav", "low.wav", "high.wav", ct);
await host.StopAsync(ct);
```

Each profile starts from the defaults, applies its configuration section, then
applies the delegate supplied in code. The example gives `phone` a
`SwitchPenalty` of 6 and a `GateDepthDb` of 35. The unkeyed profile gets a
`GateDepthDb` of 40. Named profiles start with their own defaults.
Use `AddKeyedSaFft("phone", sectionPath: "Audio:Phone")` to read `Audio:Phone`
instead. An explicit path requires `IConfiguration`. If the section is missing,
defaults and code overrides still apply.

DI keys are case-sensitive and match the name passed to
`IOptionsMonitor<FftOptions>.Get("phone")`. The standard JSON provider ignores
case in paths, so choose names that remain distinct when lowercased.
Use `IOptions<FftOptions>.Value` for the unkeyed profile. Each profile has one
separator instance, which snapshots its options at creation and retains them
across configuration reloads. The host validates profiles at startup. Outside
a host, invalid values cause `OptionsValidationException` when you first resolve
the settings or create the separator.

| Setting | Default | Tuning |
|---|---:|---|
| `MinPitchHz` | 72 Hz | Lower pitch bound for both speakers. Both bounds must be even and within 72–360 Hz. |
| `MaxPitchHz` | 360 Hz | Upper bound. The lower bound must be at most 78% of this value. |
| `GateDepthDb` | 35 dB | 12–120. Raise it to retain quiet speech or lower it to suppress noise. |
| `TimbreWeight` | 0.30 | 0–1. Zero skips computation and storage of timbre features. |
| `SwitchPenalty` | 7 | 0–100. Higher values reduce false speaker switches but can hide short turns. |
| `SeparateOverlaps` | `true` | Set to `false` to skip the second pitch search and assign overlapping speech to one speaker. |

You can also configure the separator at registration time.

```csharp
services.AddSaFft(o => o.GateDepthDb = 40);
```

## Files and streams

Output directories must exist. The file overload creates new files and preserves
existing ones. On failure or cancellation, it removes incomplete files it created.

```csharp
await using var input = File.OpenRead("call.wav");
await using var low = new FileStream("first.wav", FileMode.CreateNew, FileAccess.Write);
await using var high = new FileStream("second.wav", FileMode.CreateNew, FileAccess.Write);
await separator.SeparateAsync(input, low, high, ct);
```

- Input must be mono WAV at 4,000–384,000 Hz. Supported formats are PCM 8/16/24/32
  and IEEE Float32/64. Floating-point samples must be finite and within [−1, 1].
- Outputs are mono IEEE Float64 RIFF WAV files with the original sample count and rate.
  The first track carries the lower voice. Track assignments apply only to this recording.
- The caller owns all three streams. Supply distinct streams, with the input positioned
  at the WAV header and both outputs empty. Non-seekable input is spooled to a temporary
  file. Outputs need no seeking. Discard partial output on failure.
- Reading the header and spooling non-seekable input are asynchronous. Block I/O and
  computation are synchronous. Analysis covers the entire conversation before rendering
  starts, so use files or completed streams.
- The [console sample](../../../../../Samples/SpeakerSplit/Readme.md) includes commands for WAV and MP3.

## How it works

1. [SampleSource](../Shared/SampleSource.cs) reads WAV through the shared `Sa.Media` code.
   [AnalysisSource](../Shared/AnalysisSource.cs) prepares an 8 kHz analysis signal,
   filtering when the rate changes. The original waveform remains available for rendering.
2. [Spectrum](Core/Spectrum.cs) applies a 50 ms Hann window every 20 ms.
   The 512-point [FFT](../../Shared/Fourier.cs) is shared with Echo.
   [PitchDetector](Core/PitchDetector.cs) refines spectral peaks by parabolic interpolation.
   It scores harmonic matches for candidate pitches in 2 Hz steps between 72 and 360 Hz.
   A second search over the remaining peaks yields a candidate for the other voice.
3. [PitchRange](Core/PitchRange.cs) finds two peaks in a smoothed histogram of confident
   estimates. The silence threshold follows the 90th percentile of signal level.
   The second search excludes frequencies near the first peak. If the evidence for
   two peaks is insufficient, the separator throws `InvalidDataException`.
4. [VoicePrint](Core/VoicePrint.cs) averages relative levels for each group across
   twelve 125 Hz bands from 2 to 3.5 kHz. [Turns](Core/Turns.cs) combines spectral
   similarity with pitch. A two-state Viterbi algorithm discourages switches within
   a turn and makes them easier during quiet intervals.
5. [HarmonicMask](Core/HarmonicMask.cs) looks for persistent pitch pairs in adjacent
   frames. During overlap, it weights each frequency bin by its distance from the
   harmonics of both voices. An inverse FFT and overlap-add reconstruct the first
   estimate. Subtracting it from the mixture gives the second. Mono recordings lack
   an isolated reference channel, so this estimate is necessary.
6. [TrackWriter](../Shared/TrackWriter.cs) copies solo speech from the original,
   smooths transitions and writes both tracks. During overlap at sample rates above
   8 kHz, the tracks share frequencies above 4 kHz equally. Silence handling and
   amplitude limiting can cause the sum of the tracks to differ from the input.

## Performance and memory

See [five SpeakerSplit runs on the current recording](../../../../../Samples/SpeakerSplit/Readme.md#sample-call-timing).

One run on an Intel Core i7-7700HQ, Linux x64, .NET 10 Release used the earlier 311.832-second
version of the call. FFmpeg converted the same MP3 to both input formats. Timing excludes WAV
preparation and the application build.

| Input | Processing time | .NET allocations per call | Peak process memory |
|---|---:|---:|---:|
| 8 kHz, Float64 | 0.67 s | 1.70 MiB | 38.4 MiB |
| 16 kHz, PCM16 | 0.97 s | 2.37 MiB | 39.2 MiB |

Results depend on system load, sample rate and the amount of overlap. Measurements
used `Stopwatch`, the change in `GC.GetTotalAllocatedBytes(true)` and
`Process.PeakWorkingSet64`. Peak memory includes the runtime and loaded libraries
and varies between runs.

- Each frame stores 8 bytes of parameters and 12 bytes of spectral features.
  At 50 frames per second, this adds about **3.43 MiB per hour** beyond the
  working buffers. With `TimbreWeight = 0`, only 8 bytes per frame remain,
  about **1.37 MiB per hour**.
- The harmonic matching table uses about 508 KiB per process. Summation uses
  `Vector<float>`. FFT buffers, windows and output arrays are reused.
  Overlap separation buffers are allocated on demand.
- Each track takes `58 + 8 × N` bytes for `N` samples. At 16 kHz, both tracks
  together take about 879 MiB per hour. RIFF limits each track to 536,870,905 samples.

## Quality and verification

[Synthetic tests](../../../../../Tests/Sa.MediaTests/Speakers/Fft/AcousticSeparatorTests.cs)
cover solo turns and two seconds of overlap. During overlap, they project each
output onto both known source waveforms. The pitch pairs are 126/217, 141/196
and 185/283 Hz at different sample rates. Other tests cover octave ambiguity,
cancellation and preservation of existing files.

The [call test](../../../../../Tests/SpeakerSplit.Tests/CallTests.cs) uses FFmpeg
to decode `call.mp3` temporarily. In eight selected solo intervals, the intended
track must have more than 20 times the energy of the other track. Both tracks
must contain signal at 04:21–04:23. These intervals were used during development.
They cannot establish accuracy on other recordings or guarantee clean overlap separation.

```bash
dotnet run --project src/Tests/Sa.MediaTests -f net10.0 -c Release -- \
  -namespace Sa.MediaTests.Speakers.Fft
dotnet run --project src/Tests/SpeakerSplit.Tests -f net10.0 -c Release -- \
  -method SpeakerSplit.Tests.CallTests.AcousticSplit_FromMp3_RoutesSoloTurnsAndKeepsBothVoicesDuringOverlap
```

**Limitations.** The algorithm may mistake a pitch change for a speaker switch
or miss a short reply, whisper or laugh. A pitch difference below roughly 28%
makes the groups harder to distinguish. Near an octave, harmonics can coincide,
so such pairs alone do not trigger overlap separation. Music, noise and recordings
of a single speaker can produce two false groups.
