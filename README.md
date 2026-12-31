# Sa — infrastructure libraries for .NET 10

**English** | [Русский](README-ru.md)

Reusable building blocks for distributed .NET services: configuration, data access, transactional outbox, file storage, media, scheduling. **Native AOT compatible**, nullable enabled, no ORM.

> ⚠️ **Pre-1.0.** Every package is still on `0.x.y`, so its public API may change between releases without notice.

Choose a package below for installation, a first example and links to detailed settings.

## Try a sample

From the repository root with the .NET 10 and 11 SDKs

```bash
dotnet run --project src/Samples/InMemoryOutbox.ConsoleApp
```

No database or Docker required. Look for `All messages delivered`. [Choose another example](src/Samples/README.md).

## Configuration

- **[Sa.Configuration](src/Libraries/Configuration/Sa.Configuration/Readme.md)** — typed access to command-line arguments, and to secrets kept in files, environment variables or host-key files.
- **[Sa.Configuration.PostgreSql](src/Libraries/Configuration/Sa.Configuration.PostgreSql/Readme.md)** — keeps configuration in a PostgreSQL table, so a change applies at runtime without a redeploy.

## Data

- **[Sa.Data.PostgreSql](src/Libraries/Data/Sa.Data.PostgreSql/Readme.md)** — a thin Npgsql wrapper: keyed data sources, query helpers, typed row mapping, transactions; no ORM.
- **[Sa.Data.S3](src/Libraries/Data/Sa.Data.S3/Readme.md)** — an S3-compatible client for bucket and object operations.
- **[Sa.Data.TempFolder](src/Libraries/Data/Sa.Data.TempFolder/Readme.md)** — one controlled temp directory per purpose: safe subfolders, cleanup by age, free-space monitoring.
- **[Sa.Partitional.PostgreSql](src/Libraries/Misc/Sa.Partitional.PostgreSql/Readme.md)** — declarative table partitioning: partitions are created ahead of time, old data is dropped by retention policy.

## Outbox

The [transactional outbox](https://microservices.io/patterns/data/transactional-outbox.html) pattern: a message is written in the same transaction as the business change, then delivered with retries.

- **[Sa.Outbox](src/Libraries/Outbox/Sa.Outbox/Readme.md)** — provider-agnostic core: contracts, batching, retries, delivery status. Ships an in-memory provider for development and tests.
- **[Sa.Outbox.PostgreSql](src/Libraries/Outbox/Sa.Outbox.PostgreSql/Readme.md)** — the production-ready PostgreSQL provider.
- **[Sa.Outbox.Redis](src/Libraries/Outbox/Sa.Outbox.Redis/Readme.md)** — a Redis provider: packaged and usable, but its API may still change.

## File storage

- **[Sa.HybridFileStorage](src/Libraries/Hybrid/Sa.HybridFileStorage/Readme.md)** — work with files and folders by logical path (`FilePath`) across providers with automatic failover. Use `FileId` for direct access.
  - Providers: **[FileSystem](src/Libraries/Hybrid/Sa.HybridFileStorage.FileSystem/Readme.md)**, **[S3](src/Libraries/Hybrid/Sa.HybridFileStorage.S3/Readme.md)**, **[PostgreSQL](src/Libraries/Hybrid/Sa.HybridFileStorage.Postgres/Readme.md)**.

## Media

- **[Sa.Media](src/Libraries/Media/Sa.Media/Readme.md)** — async WAV reading, stereo cross-feed suppression and FFT-based speaker separation.
- **[Sa.Media.Onnx](src/Libraries/Media/Sa.Media.Onnx/Readme.md)** — experimental, source only. Two-speaker separation with local ONNX models on CPU. Adds ONNX Runtime to `Sa.Media`.
- **[Sa.Media.FFmpeg](src/Libraries/Media/Sa.Media.FFmpeg/Readme.md)** — an FFmpeg wrapper with bundled static binaries (win-x64, linux-x64), so there is nothing to install: metadata, audio conversion, channel split/join, stream I/O.

## Scheduling & concurrency

- **[Sa.Schedule](src/Libraries/Misc/Sa.Schedule/Readme.md)** — runs tasks on cron expressions, fixed intervals or one-shot delays, with error-handling policies, concurrency limits and start/stop at runtime.
- **[Sa.Utils.WorkQueue](src/Libraries/Misc/Sa.Utils.WorkQueue/Readme.md)** — a bounded async work queue with back-pressure and a concurrency limit that can be changed at runtime.

## Samples

Ten runnable examples — one per library, each with its run command and expected output — live in [`src/Samples/`](src/Samples/README.md).

## Building & testing

Install **.NET SDKs 10.0.404 and 11.0.100**. Libraries target `net10.0`. Tests run on both .NET 10 and .NET 11. Integration tests require **Docker**.

```bash
./build-sh/do-build.sh     # clean, restore, build
./build-sh/do-test.sh      # build and run every test
./build-sh/do-package.sh   # produce the NuGet packages
```

Plain `dotnet` works too: `dotnet build src/Sa.slnx -c Release`, then `MSBUILDDISABLENODEREUSE=1 dotnet test --max-parallel-test-modules 2 --solution src/Sa.slnx -c Release --no-build --no-restore`.

Note for contributors: the suites start real PostgreSQL and SeaweedFS containers, so how they are built, filtered and throttled is covered in [`AGENTS.md`](AGENTS.md).

## Deep dives

This README stays a map; the details live next to the code.

| Topic | Where |
|-------|-------|
| API, DI registration, options, examples | `Readme.md` in each library folder |
| Cron syntax | [English](src/Libraries/Misc/Sa.Schedule/Cron/CRON.md) · [Русский](src/Libraries/Misc/Sa.Schedule/Cron/CRON-ru.md) |
| Shared `Sa` source (linked into packages, not published) | [src/Libraries/Sa/Readme.md](src/Libraries/Sa/Readme.md) |
| Project layout, build, test and packaging rules | [AGENTS.md](AGENTS.md) |
| Domain vocabulary | [GLOSSARY.md](GLOSSARY.md) |

## License

MIT
