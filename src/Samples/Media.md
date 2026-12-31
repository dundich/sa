# FFmpeg and echo suppression

[← Samples Quick Start](README.md) · [Русский](Media-ru.md)

## 2. FFMpeg.Console

Demonstrates using `Sa.Media.FFmpeg` for audio processing with built-in FFmpeg binaries.

### What it does

1. Gets FFmpeg version.
2. Lists available codecs.
3. Converts `data/input.mp3` → `data/output.wav` (mono PCM_S16LE).

### Run

```powershell
dotnet run --project FFMpeg.Console
```

### Expected output

```
Hello, [Sa.Media.FFmpeg]!
ffmpeg version 6.x...
[aac, ac3, flac, ..., pcm_s16le, ...]
```

## 10. Echo

The sample resolves `IEchoSeparator` through `AddSaEcho()` and calls `SeparateAsync`.
It generates six seconds of stereo audio with channel leakage when no argument is supplied.
You can also pass your own stereo WAV. The sample prints the output size and deletes its temporary files.

Run from the repository root

```bash
dotnet run --project src/Samples/Echo
dotnet run --project src/Samples/Echo -- recording.wav
```
