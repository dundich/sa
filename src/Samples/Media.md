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

Demonstrates cross-feed channel separation on `Sa.Media`: a stereo recording is processed so that content shared by both channels is suppressed — a simple "remove the vocal" effect.

### What it does

1. Reads a stereo WAV (path from the first argument).
2. Runs `CrossFeedSeparator` with `AudioSeparationOptions`.
3. Writes the result to a temporary `.wav` file, prints its size, then deletes it.

### Run

```powershell
# From the repository root; without an argument the sample uses
# src/Tests/Sa.MediaTests/data/pсmS16Le.wav
dotnet run --project Echo -- <path-to-stereo-wav>
```

The default path is resolved relative to the repository root, so run this one from there rather than from `src/Samples`.

### Expected output

```
Wrote suppressed output: <random>.wav
Output size: 96077 bytes
Result deleted.
```
