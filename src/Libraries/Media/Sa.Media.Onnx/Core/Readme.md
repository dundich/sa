# Two-speaker separation with ONNX on CPU

[← Sa.Media.Onnx](../Readme.md) · [Русский](Readme-ru.md)

[TwoSpeakerSeparator](TwoSpeakerSeparator.cs) splits a conversation into two time-aligned
mono WAV tracks. Open both at the same start time in an editor to hear each turn in its
original position. Both tracks can be silent during pauses or active during overlaps.
The algorithm needs neither a transcript nor the speakers’ names.

**When to use it.** Choose a recording with exactly two speakers and at least a few
seconds of isolated speech from each. The separator builds new profiles for each recording,
so the same person may appear on different tracks across recordings. If separate microphones
already feed the left and right channels, keep the channels and consider
[Echo](../../Sa.Media/Echo/Readme.md) for crosstalk suppression.

[Quick start](#quick-start) · [Models](#models) · [CPU and memory](#cpu-and-memory) ·
[Disk](#disk) · [API](#api) · [Check the output](#check-the-output) · [Limitations](#limitations)

## Quick start

Run the Bash commands from the repository root. See [global.json](../../../../../global.json)
for SDK selection. The example used SDKs 11.0.100 and 10.0.404 and runs on .NET 10.
Install `curl` and `sha256sum` to download the weights.
[SpeakerSplitOnnx](../../../../Samples/SpeakerSplitOnnx/Readme.md) uses
[bundled FFmpeg](../../Sa.Media.FFmpeg/Readme.md) for MP3 files on Linux x64 and Windows x64.
Mono WAV input skips conversion.

```bash
models=src/Libraries/Media/Sa.Media.Onnx/models
out=src/artifacts/SpeakerSplitOnnx/demo
sample=src/Tests/SpeakerSplit.Tests/data/call.mp3

# Run once manually if the weights are missing
bash src/Libraries/Media/Sa.Media.Onnx/models/download-models.sh
dotnet run -c Release --project src/Samples/SpeakerSplitOnnx -- --help
dotnet run -c Release --project src/Samples/SpeakerSplitOnnx -- \
  "$sample" "$out" --stats
```

The sample prints the paths to `$out/speaker-1.wav` and `$out/speaker-2.wav`.
Both are mono IEEE Float64 WAV files (`double` samples in [−1, 1]) with the sample rate
and sample count of the decoded input. Choose a new directory for each run.
The sample refuses to overwrite existing tracks.

### Arguments and options

```text
SpeakerSplitOnnx <input.mp3|mono.wav> [model-directory] <output-directory> [options]
```

`dotnet run` passes everything after `--` to the application. Use `-c Release` for
an optimized build. After building once in the same configuration, add `--no-build`
before the separator to reuse that build.

| Argument or option | Effect | Default |
|---|---|---|
| `input.mp3` or `mono.wav` | Reads the file. For MP3, selects the first audio stream and mixes it down to mono at its original sample rate | Required |
| `model-directory` | Locates the ONNX weights | `src/Libraries/Media/Sa.Media.Onnx/models` in the repository or `models` beside the deployed application |
| `output-directory` | Creates the directory if needed | Required |
| `--threads N` | Sets ONNX Runtime threads per operation, from 1 to `Environment.ProcessorCount` | The smaller of 2 and the logical processor count |
| `--cache DIR` | Saves model outputs to disk for later runs | Off |
| `--stats` | Reports threads, elapsed seconds, managed bytes allocated and peak process memory to stderr | Off |
| `-h`, `--help` | Displays help. Omit file paths | — |

Use one thread to leave CPU time for other tasks. This example specifies a private cache
with `--cache`. You can also pass the cache directory as the fourth positional argument.
Use only one of these forms per run.

```bash
umask 077
dotnet run -c Release --no-build --project src/Samples/SpeakerSplitOnnx -- \
  "meeting.wav" "$models" "out/meeting-1" --threads 1 --stats --cache "out/private-cache"
```

Press `Ctrl+C` to request cancellation. An active model call may need to finish first.
Exit code 0 means success, 2 indicates a syntax error and 1 indicates a failure such as
an existing output file or a missing model.

## Models

ONNX files contain computation graphs and trained weights. The
[CPU adapter](../CpuModel.cs) loads them through
[ONNX Runtime for C#](https://onnxruntime.ai/docs/get-started/with-csharp.html).
`Sa.Media.Onnx` depends on `Sa.Media` and `Microsoft.ML.OnnxRuntime`.

[Download the weights](../models/Readme.md) before running the sample.
The sample reads local files. Run the download script manually.

**Do I need all three models at 16 kHz?** The first two models identify who speaks when.
Any input rate, including 16 kHz, requires the third model if the separator detects overlap.
Download all three for general use. When there is no overlap, SepFormer stays unopened.

| Model card | Local file | Size | Task and Float32 tensor shapes |
|---|---|---:|---|
| [Pyannote segmentation 3.0](https://huggingface.co/onnx-community/pyannote-segmentation-3.0) | `segmentation.onnx` | 5.71 MiB | 10 seconds at 16 kHz, `[1,1,160000]` → 589 frames × 7 activity scores |
| [ReDimNet2 B3](https://huggingface.co/ne0xlabs/redimnet2-onnx) | `embedding.onnx` | 17.21 MiB | Speech at 16 kHz, `[1,T]` → 192-dimensional voice embedding |
| [SepFormer Libri2Mix](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx) | `sepformer.onnx` | 101.15 MiB | Mixture at 8 kHz, `[1,T]` → `[1,T,2]` with interleaved samples. Input is padded to a multiple of 8 |

`T` is the model input sample count. The [download script](../models/download-models.sh)
reads the [URLs and SHA-256 checksums](../models/manifest.txt). It skips verified files
and renames each `.part` file only after verification. Copy the completed directory to
an offline machine if needed. Use these specific exports and check the terms on each model card.

### How the separator produces two tracks

1. [AnalysisSource](../../Sa.Media/Speakers/Shared/AnalysisSource.cs) prepares an 8 kHz
   analysis signal. [ModelInput](ModelInput.cs) feeds it to the first two models at 16 kHz.
   The original audio remains available for output. [Diarizer](Diarizer.cs) advances the
   window by 2 seconds, maps scores to 10 ms frames and combines decisions from adjacent
   windows. The seven classes cover silence, three local speakers and three possible pairs.
2. Speaker labels can swap between windows. The separator extracts embeddings from isolated
   speech lasting at least 200 ms. [VoiceProfiles](VoiceProfiles.cs) uses spherical k-means
   to group examples of at least 800 ms into two profiles. Similarity to each profile
   determines track assignment. [Pitch](PitchGuide.cs) helps resolve short ambiguous turns
   when the voices differ enough.
3. For isolated speech, [TrackWriter](../../Sa.Media/Speakers/Shared/TrackWriter.cs) copies
   original samples to the selected track and keeps the other quiet. Fades extend 10 ms
   on each side of a boundary.
4. For overlaps, [OverlapSeparator](OverlapSeparator.cs) runs SepFormer on blocks of up to
   5 seconds with up to 750 ms of context on each side. Least squares fitting adjusts the
   gain and polarity of estimates `a` and `b`. For input mixture `x`, the separator splits
   the residual `x − a − b` equally. Comparing both embeddings with the profiles restores
   track order. Simple subtraction would require a clean reference voice that mono input lacks.

## CPU and memory

| Resource | Measurement environment | Planning a run |
|---|---|---|
| CPU | Intel Core i7-7700HQ, 4 cores, 8 logical processors, 2.8 GHz, AVX2 | CPU inference requires no GPU. Start with `--threads 2` or use `--threads 1` under a tight CPU quota |
| RAM | 15.5 GiB available to the system | Measure peak usage on your most demanding recording. Leave room for the OS, overlap model and other jobs |
| Disk | LITEON CV3-8D128 SSD, 119.2 GiB, ext4. Temporary files and outputs shared a drive | The separator reads the input several times. A local SSD helps with frequent seeks and many cache files |
| Runtime | Linux Mint 22.3 x64, .NET 10 Release, Microsoft.ML.OnnxRuntime 1.32.0 | Install the native ONNX Runtime library for your platform. See [Directory.Packages.props](../../../../Directory.Packages.props) for the version |

Minimum CPU and RAM requirements have not been measured. `--threads` sets `IntraOpNumThreads`
for each session. The process also uses .NET and I/O threads. More threads may not improve
throughput. For batch jobs, start with one recording at a time. Concurrent processes each
load their own models and compete for RAM and CPU.

### Buffer sizes

- [SampleSource](../../Sa.Media/Speakers/Shared/SampleSource.cs) reads the header through
  [AsyncWavReader](../../Sa.Media/Wav/AsyncWavReader.cs) and holds up to 80,000 original
  `double` samples (625 KiB). Rates other than 8 kHz also require an analysis window
  of up to 625 KiB and filter coefficients.
- Each run shares an input tensor of up to 160,000 `float` values (625 KiB) across calls.
  The [adapter](../CpuModel.cs) passes `Memory<float>` to ONNX Runtime without copying
  the input. Each model output gets a separate array.
  [CreateTensorValueFromMemory](https://onnxruntime.ai/docs/api/csharp/api/Microsoft.ML.OnnxRuntime.OrtValue.html)
  pins the memory until disposal of `OrtValue`. It cannot accept a `Stream` directly.
  Read block size is independent of model window size. Pyannote uses a 10-second window
  at 16 kHz assembled from blocks and advanced by 2 seconds. Smaller reads leave the
  tensor size unchanged.
- Both file and stream methods keep 8,192 samples plus two fade regions per output track.
  Overlap processing reuses two buffers of 52,000 `double` samples each. Activity labels
  and voice embeddings grow with recording duration.
- Native sessions open on first inference. Recordings without overlaps skip SepFormer.
  `CpuModel.Open` disables thread spinning (`session.intra_op.allow_spinning=0`) and
  weight prepacking (`session.disable_prepacking=1`). Caching hashes only the models used.

### Measuring resource use

`--stats` reports `seconds` for `SeparateAsync`, `allocated_bytes` as the change in
`GC.GetTotalAllocatedBytes(true)` and `peak_working_set_bytes` from `Process.PeakWorkingSet64`.
Time and managed allocations include lazy session initialization on first use.
MP3 decoding happens before measurement. The peak covers the entire SpeakerSplitOnnx process
since startup, including native memory. It excludes the FFmpeg child process.
Cumulative allocations and peak RAM measure different things.

The comparison used the first 36 seconds of the sample call as mono Float64 at 8 kHz,
two ONNX threads and no cache. Both implementations used the same counters around
the separator call.

| Implementation | Managed allocations | Peak process memory |
|---|---:|---:|
| Before optimization (`e4ec3a0b`) | 39.47 MiB | 661.49 MiB |
| Block processing | 3.32 MiB | 593.20 MiB |

In this run, allocations fell by 91.6% and peak process memory by 10.3%.
Results vary with overlap frequency, runtime version and system load. These runs cannot
establish a speed difference. System load changed and the earlier version opened sessions
before timing began. To measure performance locally, run the same WAV several times
without `--cache`. Divide `seconds` by the recording duration in seconds to get processing
time per second of audio.

A separate run on the same clip with one SepFormer call and `--threads 1` took 37.2 seconds.
Peak process memory was about 593 MiB. After conversion to 16 kHz with FFmpeg, the separator
produced two WAV files of 576,000 samples each and peaked at 593.5 MiB. These were single
runs under load. Long overlaps can substantially increase both time and peak memory.

```bash
ffmpeg -nostdin -n -v error -i "$sample" -t 36 -ac 1 -c:a pcm_f64le "$out/clip.wav"
dotnet run -c Release --no-build --project src/Samples/SpeakerSplitOnnx -- \
  "$out/clip.wav" "$models" "$out/measure" --threads 2 --stats
```

### Where memory use peaks

A separate diagnostic run used the same 36 seconds at 8 kHz with two threads.
The table shows snapshots of resident process memory (`Process.WorkingSet64`) and
estimated managed memory (`GC.GetTotalMemory(false)`) around ONNX Runtime calls.
Use `--stats` for the overall run summary.

| Stage | Process, MiB | Managed, MiB |
|---|---:|---:|
| Before ONNX Runtime initialization | 30.6 | 0.10 |
| Before WAV separation | 53.1 | 0.13 |
| After first Pyannote call | 88.5 | 2.22 |
| After first ReDimNet2 call | 197.6 | 2.30 |
| After turn analysis, before opening SepFormer | 357.6 | 2.69 |
| Immediately after opening SepFormer | 468.4 | 2.71 |
| Immediately after first SepFormer inference | 598.8 | 2.74 |
| After writing both tracks | 599.3 | 3.71 |

Opening SepFormer and running its first inference added about 241 MiB to process memory
and about 0.05 MiB to managed memory. Weights, intermediate tensors and native runtime
buffers can exceed the ONNX files’ disk footprint. These counters cannot attribute all
memory precisely to individual models, libraries and the runtime.

On the C# side, window length, the number of open sessions and concurrent recordings
affect peak usage. Reducing `--threads` controls CPU load without imposing a RAM limit.
Sessions may retain buffers for subsequent calls. The DI container disposes the adapters
at shutdown.

## Disk

Each track uses `58 + 8 × N` bytes, where `N` is the sample count per channel.
Estimate `N` by multiplying the sample rate in Hz by the duration in seconds.
Both tracks retain all pauses. For the sample call, each file takes 19,957,306 bytes,
about 38.1 MiB combined.

| Rate | One track per hour | Both tracks per hour | Peak per hour of MP3 including temporary WAV | Maximum whole minutes per output WAV |
|---|---:|---:|---:|---:|
| 8 kHz | 219.7 MiB | 439.5 MiB | 659.2 MiB | 1118 |
| 16 kHz | 439.5 MiB | 878.9 MiB | 1318.4 MiB | 559 |
| 44.1 kHz | 1211.2 MiB | 2422.5 MiB | 3633.7 MiB | 202 |
| 48 kHz | 1318.4 MiB | 2636.7 MiB | 3955.1 MiB | 186 |
| 96 kHz | 2636.7 MiB | 5273.4 MiB | 7910.2 MiB | 93 |

Sizes are rounded. An hour of 48 kHz MP3 needs about 3.86 GiB of free space for audio.
Allow for these additional costs and limits.

- **Weights** take about 124.1 MiB once. The table excludes the repository, NuGet packages,
  build outputs, bundled FFmpeg and the source file itself.
- **Seekable WAV input** is read directly. For MP3,
  [InputAudio](../../../../Samples/SpeakerSplitOnnx/InputAudio.cs) creates one Float64 WAV
  in the system temporary directory and deletes it on disposal. For a non-seekable WAV
  stream, the separator copies the input to disk in its original encoding through the end
  of the stream and deletes the copy on close. Check free space on the temporary volume too.
- **Caching** is optional. The key uses SHA-256 hashes of the weights and input tensor.
  Repeated segments can skip inference. The sample call used about 9.3 MiB on ext4.
  The cache has no size limit or automatic cleanup. It contains audio fragments and voice
  embeddings. Keep it private and delete it after use. Disable caching when comparing CPU settings.
- **RIFF** limits each output to 536,870,905 samples (about 4 GiB). The writer does not
  support RF64. At 384 kHz the limit is about 23 minutes. Downsample long conversations
  with FFmpeg if needed. Splitting a recording into independent files can change speaker order.

## API

The [registration methods](../Setup.cs) accept a delegate that configures
[OnnxSpeakerOptions](../OnnxSpeakerOptions.cs). `AddSaOnnxSpeakers` and
`AddKeyedSaOnnxSpeakers` read `Media:Speakers:Onnx` when DI provides `IConfiguration`.
Use `sectionPath` to override the path. Code settings apply after section binding.
See the [appsettings.json registration example](../../../../Samples/SpeakerSplitOnnx/Readme.md#dependency-injection).
Validation runs at host startup or when options are first resolved.

### WAV files

For a console application, add `Sa.Media.Onnx` and `Microsoft.Extensions.DependencyInjection`.
In a hosted application, register services with the host and inject `ISpeakerSeparator`
through the constructor. In these examples, `ct` is the caller’s cancellation token.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Onnx;

using var provider = new ServiceCollection()
    .AddSaOnnxSpeakers(o =>
    {
        o.ModelsDirectory = "src/Libraries/Media/Sa.Media.Onnx/models";
        o.Threads = 1;
    })
    .BuildServiceProvider();

var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("meeting.wav", "voice-a.wav", "voice-b.wav", ct);
```

Output directories must exist. The file method creates new files only and removes the
outputs it created if an exception occurs. DI disposes the models with the container.
Reuse the same sessions to process multiple recordings sequentially.

### Streams

```csharp
await using var input = File.OpenRead("meeting.wav");
await using var a = new FileStream("a.wav", FileMode.CreateNew, FileAccess.Write);
await using var b = new FileStream("b.wav", FileMode.CreateNew, FileAccess.Write);
await separator.SeparateAsync(input, a, b, ct);
```

Use three distinct streams. Position the input at the beginning of the WAV.
The separator writes both outputs sequentially with complete headers, without seeking.
All streams remain open. Discard partial outputs after cancellation or failure.
Block reads, writes and inference run synchronously. For servers with asynchronous HTTP
streams, use a background worker with local files and limit concurrent jobs.

**Latency.** The separator analyzes the whole recording and refines turn boundaries
before writing tracks. Block processing saves RAM. Use this mode for completed recordings.
Live streaming is unsupported.

## Check the output

The [original call and separated tracks](../../../../Samples/SpeakerSplitOnnx/audio/) each last 311.832 seconds.
The table shows rounded RMS levels relative to full scale from a reference run.
Track order is determined independently for each recording.

| Time | Track 1 | Track 2 | Listen for |
|---|---:|---:|---|
| 00:19–00:22 | Silence | −31.6 dBFS | First isolated turn |
| 00:27–00:31 | −22.8 dBFS | Silence | The other speaker’s reply |
| 04:21–04:23 | −21.0 dBFS | −30.2 dBFS | Overlap, possibly with traces of the other voice |

For a manual check, put [FFmpeg](https://ffmpeg.org/ffmpeg.html) and `ffprobe` on `PATH`.
Use `out` and `sample` from the quick start. The first command creates a 16 kHz mono WAV.
The second separates it. The loop checks the original outputs and extracts the same
two seconds of overlap from each track for separate listening.

```bash
ffmpeg -nostdin -n -v error -i "$sample" -map 0:a:0 -ac 1 -ar 16000 \
  -c:a pcm_f64le "$out/mono16.wav"
dotnet run -c Release --no-build --project src/Samples/SpeakerSplitOnnx -- \
  "$out/mono16.wav" "$out/split16" --stats

for n in 1 2; do
  ffprobe -v error -show_entries stream=codec_name,channels,sample_rate,duration_ts,duration \
    "$out/speaker-$n.wav"
  ffmpeg -nostdin -n -v error -ss 261 -t 2 -i "$out/speaker-$n.wav" \
    -c:a pcm_f64le "$out/overlap-$n.wav"
done
```

For the original MP3, expect `pcm_f64le`, one channel and 2,494,656 samples per track
at 8,000 Hz. The 16 kHz version has twice as many samples. Upsampling cannot recover
frequencies lost during recording.

### Automated tests

```bash
dotnet test --project src/Tests/Sa.Media.OnnxTests -c Release
dotnet test --project src/Tests/SpeakerSplit.Tests -c Release

# Only on explicit request. Verifies weights and downloads missing files.
dotnet run --project src/Tests/SpeakerSplit.Tests -c Release -f net10.0 -- -explicit only -trait "kind=live"
```

- [Separator tests](../../../../Tests/Sa.Media.OnnxTests/TwoSpeakerSeparatorTests.cs)
  cover agreement between files, streams and arrays, partial final blocks and cancellation.
- [Sample tests](../../../../Tests/SpeakerSplit.Tests/CallTests.cs) use `Sa.Media.FFmpeg`
  to create temporary PCM16 at 8 kHz, PCM24 at 16 kHz, Float32 at 44.1 kHz and Float64
  at 48 kHz. Fixed labels allow conversion checks without model weights.
- A regular run skips `kind=live`. Only the explicit command runs the
  [script](../models/download-models.sh) and checks the entire call.
  `SA_SPEAKER_MODELS` changes the test weights directory and `SA_SPEAKER_CACHE` selects
  an optional private test cache. The CLI takes the model path and `--cache` as arguments.
  The test checks a 100:1 energy ratio threshold for isolated turns and activity on
  both tracks during overlap. It covers this particular recording. Evaluating accuracy
  on other voices requires labeled examples.

## Limitations

| Situation | Behavior and recommendations |
|---|---|
| WAV input | Mono, 4,000–384,000 Hz, PCM 8/16/24/32 or IEEE Float32/64. Floating-point samples must be finite and in [−1, 1]. Check peaks for clipping |
| Too little isolated speech | Profile creation may fail with `InvalidDataException`. Try a longer conversation with distinct turns |
| One or more than two speakers | The speaker count is fixed. One voice may split across tracks or multiple voices may merge |
| Noise, echo, music, similar voices or short replies | Turns can be missed or assigned to the wrong track. There is no dedicated noise suppression |
| Overlap | SepFormer separates frequencies up to 4 kHz. At 16, 44.1 or 48 kHz the residual above this limit is shared equally. Isolated speech keeps its original bandwidth |
| Summing the outputs | Silence, fades, clipping and model errors can change the signal. Bitwise reconstruction is not guaranteed |
| Missing ONNX file | The sample reports the path. Run the [download script](../models/download-models.sh) manually. On a SHA-256 mismatch, inspect the file and move the damaged copy aside before retrying |
