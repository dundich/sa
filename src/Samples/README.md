# Samples Quick Start

[Русский](README-ru.md)

Run these examples with the .NET 10 and 11 SDKs. Commands in the detailed guides assume you are in `src/Samples`.

## Start without Docker

From the repository root with the .NET 10 and 11 SDKs

```bash
dotnet run --project src/Samples/InMemoryOutbox.ConsoleApp
```

Expect four deliveries and `All messages delivered`.

## Choose an example

- [Web configuration and dynamic settings](Configuration.md)
- [FFmpeg and echo suppression](Media.md)
- [SpeakerSplit — split mono WAV using FFT without ONNX or models](SpeakerSplit/Readme.md)
- [SpeakerSplitOnnx — split MP3 or mono WAV using ONNX](SpeakerSplitOnnx/Readme.md)
- [File storage and partitioning](Storage.md)
- [In-memory and PostgreSQL delivery](Outbox.md)
- [Scheduling and work queues](Background.md)

## Stopping Infrastructure

```powershell
docker compose -f src/Samples/docker-compose.yml stop db
```
