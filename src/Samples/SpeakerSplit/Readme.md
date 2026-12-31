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

See [FFT registration](../../Libraries/Media/Sa.Media/Speakers/Fft/Setup.cs)
and [configuration and limitations](../../Libraries/Media/Sa.Media/Speakers/Fft/Readme.md).
