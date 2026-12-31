# AcousticSplit

[← Samples](../README.md) · [Русский](Readme-ru.md)

The AcousticSplit sample has moved to [SpeakerSplit](../SpeakerSplit/Readme.md).
It uses FFT to split a mono WAV recording into two voice tracks on the CPU.
The sample registers `ISpeakerSeparator` through `AddSaFft()` from `Sa.Media`.
It runs offline without model weights or ONNX Runtime.

## Run from the repository root

Choose a recording where each speaker talks alone for at least a few seconds.
Pass the input WAV and a new output directory.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
  "meeting.wav" "out/meeting"
```

The sample creates the directory if needed. Both tracks retain the original sample
rate and duration. `speaker-1.wav` contains the lower-pitched voice and
`speaker-2.wav` the higher-pitched voice. The console reports elapsed time in seconds,
managed allocations in bytes and peak process working set in bytes.

## Check the result

[Try the sample call](../SpeakerSplit/Readme.md#try-the-sample-call) for the MP3
conversion command and audio files. Listen to both tracks at 19 and 27 seconds
to compare individual turns. At 261 seconds the voices overlap and traces of
the other speaker may be audible on each track.

See [FFT registration](../../Libraries/Media/Sa.Media/Speakers/Fft/Setup.cs)
and [profile settings, measurements and limitations](../../Libraries/Media/Sa.Media/Speakers/Fft/Readme.md).
