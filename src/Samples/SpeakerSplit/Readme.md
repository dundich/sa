# SpeakerSplit

[← Samples](../README.md) · [Русский](Readme-ru.md) · [With ONNX](../SpeakerSplitOnnx/Readme.md)

[Original call](audio/call.mp3) · [Track 1](audio/speaker-1.wav) · [Track 2](audio/speaker-2.wav)

Split a mono WAV into two voice tracks on the CPU. The sample registers
`ISpeakerSeparator` with `AddSaFft()` from `Sa.Media`. It needs no model files
or ONNX Runtime. For best results, each speaker should talk alone for several seconds.

## Run from the repository root

```bash
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
  "meeting.wav" "out/meeting"
```

Choose a new output directory for each run. Both files keep the input sample rate
and duration. The lower pitch range goes to `speaker-1.wav` and the higher one to
`speaker-2.wav`. The console reports elapsed time, managed allocations and peak working set.

## Try the sample call

Use FFmpeg on your PATH to decode the MP3 once. The sample itself only needs the WAV.

```bash
dir=src/artifacts/SpeakerSplit
mkdir -p "$dir"
ffmpeg -nostdin -n -v error -i src/Samples/SpeakerSplit/audio/call.mp3 \
  -map 0:a:0 -ac 1 -c:a pcm_f64le "$dir/input.wav"
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
  "$dir/input.wav" "$dir/result"
```

Listen to both tracks at 19, 27 and 261 seconds. At the last timestamp the speakers
overlap and some of the other voice may still be audible.

## Sample call timing

The [call.mp3](audio/call.mp3) recording lasts **5 min 8.6 s** and occupies 926,685 bytes.
On an Intel Core i7-7700HQ (Linux x64, .NET 10, Release), median FFT separation
time across five runs without ONNX was **0.822 s**, about 375× real time.

| Measurement | Median |
|---|---:|
| FFmpeg decoding from MP3 to 8 kHz mono Float64 WAV | 0.425 s |
| FFT separation including both WAV writes (`seconds` field) | 0.822 s |
| End to end from FFmpeg startup to SpeakerSplit exit | **1.421 s** |

FFT times in run order were 1.014, 0.869, 0.761, 0.822 and 0.808 seconds.
Each run decoded the MP3 again and then launched the prebuilt `SpeakerSplit.dll`
with `dotnet`. Timings exclude compilation. Both output tracks matched the files
in `audio` byte for byte on all five runs.

See [FFT registration](../../Libraries/Media/Sa.Media/Speakers/Fft/Setup.cs)
and [configuration and limitations](../../Libraries/Media/Sa.Media/Speakers/Fft/Readme.md).
