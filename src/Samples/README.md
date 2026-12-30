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
- [Two-speaker separation from MP3 or mono WAV on CPU](SpeakerSplit/Readme.md) (Russian)
- [File storage and partitioning](Storage.md)
- [In-memory and PostgreSQL delivery](Outbox.md)
- [Scheduling and work queues](Background.md)

## Stopping Infrastructure

```powershell
docker compose -f src/Samples/docker-compose.yml stop db
```
