# SpeakerSplitOnnx

[← Samples](../README.md) · [Русский](Readme-ru.md) · [Without ONNX](../SpeakerSplit/Readme.md)

[Original call](audio/call.mp3) · [Track 1](audio/speaker-1.wav) · [Track 2](audio/speaker-2.wav)

This .NET 10 sample separates a two-person conversation into two time-aligned mono WAV
tracks. It accepts MP3 or mono WAV input at 4–384 kHz. Both `speaker-1.wav` and
`speaker-2.wav` use IEEE Float64 and retain the decoded input’s sample rate and sample
count. Track numbers are arbitrary. Each turn starts at its original time. Both tracks
can be silent during pauses or active when the speakers overlap.

The [speaker separation guide](../../Libraries/Media/Sa.Media.Onnx/Core/Readme.md)
covers CPU specifications, memory measurements, disk space estimates, C# examples
and timestamps for checking the sample call.
The [model guide](../../Libraries/Media/Sa.Media.Onnx/models/Readme.md) lists the required files and direct downloads.

## Run from the repository root

The sample reads local weights from `src/Libraries/Media/Sa.Media.Onnx/models/`.
If the weights are missing, run
`bash src/Libraries/Media/Sa.Media.Onnx/models/download-models.sh` once.
The script downloads 124.1 MiB and verifies the SHA-256 checksums. It requires Bash,
`curl` and `sha256sum`. Separation runs offline on the CPU without a GPU.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplitOnnx -- \
    src/Samples/SpeakerSplitOnnx/audio/call.mp3 src/artifacts/SpeakerSplitOnnx/demo --stats
```

Use a new output directory for each run. The sample preserves existing WAV files.

### Options

```text
SpeakerSplitOnnx <input.mp3|mono.wav> [model-directory] <output-directory> [options]
```

| Option | Purpose |
|---|---|
| `--threads N` | Threads per ONNX Runtime operation, from 1 to the logical processor count. Defaults to at most two |
| `--cache DIR` | Private cache directory. Caching is off by default |
| `--stats` | Reports processing time, managed allocations and peak process memory |
| `--help` or `-h` | Shows help without processing a file |

This example uses a custom model directory and one ONNX thread.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplitOnnx -- \
    "meeting.wav" "/opt/speech/models" "out/meeting" --threads 1 --stats
```

## Dependency injection

[Program.cs](Program.cs) reads [appsettings.json](appsettings.json) beside the application.
When you use `dotnet run`, the build copies the file from the project directory.
You can configure both audio conversion and speaker separation.

```json
{
  "Media": {
    "FFmpeg": { "MaxConcurrentConversions": 1 },
    "Speakers": {
      "Onnx": {
        "Threads": 1,
        "MaxConcurrentSeparations": 1,
        "ModelsDirectory": "src/Libraries/Media/Sa.Media.Onnx/models",
        "CacheDirectory": null
      }
    }
  }
}
```

Both `AddSaOnnxSpeakers` and `AddKeyedSaOnnxSpeakers` read `Media:Speakers:Onnx` by default.
Pass `sectionPath: "Audio:Calls"` to either method to select another section.
Without `IConfiguration`, configure the options in code and omit `sectionPath`.

Relative paths resolve from the working directory. This example assumes the repository
root. If you omit `ModelsDirectory`, the sample looks for `Sa.Media.Onnx/models` in the
source tree or `models` beside the executable in a standalone deployment.
Explicit CLI arguments override JSON settings.

[ONNX separator registration](../../Libraries/Media/Sa.Media.Onnx/Setup.cs) creates three
CPU adapters from `Sa.Media.Onnx`. The following example assumes the application has
registered `IConfiguration` and has local model weights.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.FFmpeg;
using Sa.Media.Speakers;
using Sa.Media.Onnx;

services
    .AddSaFFmpeg(b => b.FromConfiguration("Media:FFmpeg"))
    .AddSaOnnxSpeakers(o => o.MaxConcurrentSeparations = 1);
```

```csharp
public sealed class CallProcessor(ISpeakerSeparator separator)
{
    public Task SplitAsync(string input, string first, string second, CancellationToken ct)
        => separator.SeparateAsync(input, first, second, ct);
}
```

For a separate profile, replace `AddSaOnnxSpeakers` with `AddKeyedSaOnnxSpeakers("calls", b => ...)`
and inject `[FromKeyedServices("calls")] ISpeakerSeparator separator`.
The DI key also names the options in `IOptionsMonitor<OnnxSpeakerOptions>.Get("calls")`.
Choose `sectionPath` independently of the key. For the default registration, read
`IOptions<OnnxSpeakerOptions>.Value`.

Each profile has a singleton separator and one adapter per model role.
The container disposes the adapters. The separator captures settings on first resolution.
Rebuild the container to apply JSON changes. `Threads` controls the thread count for a
single ONNX operation. `MaxConcurrentSeparations` limits concurrent recordings per profile
and defaults to one. Higher values require adapters that support concurrent calls.

## How it works

[Sa.Media.Speakers](../../Libraries/Media/Sa.Media/Speakers/Readme.md) processes audio in blocks.
[CpuModel](../../Libraries/Media/Sa.Media.Onnx/CpuModel.cs) connects the internal
`ISpeakerModel` interface to the native Microsoft.ML.OnnxRuntime CPU engine.
Applications access the separator through `ISpeakerSeparator`.

1. [Pyannote segmentation 3.0](https://huggingface.co/onnx-community/pyannote-segmentation-3.0)
   detects speech in 10-second windows spaced 2 seconds apart. The separator combines
   decisions from overlapping windows on a 10 ms grid.
2. [ReDimNet2 B3](https://huggingface.co/ne0xlabs/redimnet2-onnx) extracts voice embeddings
   from isolated speech. Spherical k-means groups them into two profiles. The separator
   matches speaker labels in each window to those profiles. For short ambiguous turns,
   it also compares pitch when the speakers’ median pitches differ enough.
3. The separator copies isolated speech from the original waveform. During overlaps,
   [SepFormer Libri2Mix](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx)
   estimates two signals. A least squares fit adjusts gain and polarity. Each estimate
   receives half the residual `x - a - b`. Comparison with the profiles determines
   track order for each segment. The separator smooths transitions and clamps samples
   to [−1, 1].

Input and output processing uses `double` samples. The models use Float32.
The first two models analyze a 16 kHz copy. The algorithm requires no speech recognition.

The algorithm assumes exactly two speakers. Each needs isolated speech, preferably
several seconds. Short turns, noise and similar voices can cause assignment errors.
Too little isolated speech to build the profiles can cause an `InvalidDataException`.

## Stream processing

Both file and stream overloads read audio in windows and write each track sequentially.
The separator builds profiles across the entire recording before refining boundaries
and writing the output. This makes it unsuitable for live broadcasts.
The separator copies non-seekable input to a temporary file. Output streams can be
non-seekable. The caller retains ownership of all three streams. Discard partial
output after a failure or cancellation.

```csharp
await separator.SeparateAsync(inputStream, firstStream, secondStream, ct);
```

Audio buffers have bounded sizes. Activity labels and voice embeddings grow with
recording duration. Native model memory is separate. The separator loads SepFormer
only when it detects overlap and finds no cached result.

Above 8 kHz, isolated speech retains its original bandwidth. During overlap, SepFormer
separates frequencies up to 4 kHz. The separator shares the residual, including
higher frequencies, equally between tracks. Each track must fit in a standard
RIFF WAV file (under 4 GiB).

## Testing

The compressed recording `call.mp3` lives in `src/Tests/SpeakerSplit.Tests/data`.
The sample and tests share `InputAudio.OpenAsync`. For MP3 input, it uses `Sa.Media.FFmpeg`
to create a temporary mono IEEE Float64 WAV at the original sample rate.
Disposing `InputAudio` removes the temporary directory. Existing WAV input stays in place.

FFmpeg tests convert an MP3 excerpt to PCM16 at 8 kHz, PCM24 at 16 kHz, Float32 at
44.1 kHz and Float64 at 48 kHz. Fixed turn boundaries let the tests check these formats
without downloading models. The separate `kind=live` test runs the script to verify
weights and download missing files, then processes the entire recording.
`SA_SPEAKER_MODELS` changes the model directory and `SA_SPEAKER_CACHE` sets the test cache.

```bash
dotnet test --project src/Tests/SpeakerSplit.Tests
# Run only the live test with model weights
dotnet run --project src/Tests/SpeakerSplit.Tests -c Release -f net10.0 -- -explicit only -trait "kind=live"
```

To enable caching in the sample, pass `--cache DIR`. With an explicit model directory,
you can also supply the cache directory as the fourth positional argument. Subsequent
runs reuse intermediate results keyed by checksums of the model and input data.
The cache contains audio fragments and voice embeddings. Keep it private and delete
it after processing. Caching is off by default.
