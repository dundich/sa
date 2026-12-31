# File storage and partitioning

[← Samples Quick Start](README.md) · [Русский](Storage-ru.md)

## 3. HybridFileStorage.Console

Demonstrates `Sa.HybridFileStorage` — an abstracted file storage layer with automatic provider failover.

### What it does

1. Registers `InMemoryFileStorage` as the primary provider.
2. Uploads a text file (`"Hello, HybridFileStorage!"`).
3. Formats the address with `file.ToAddressString()` and restores it with `storage.File(FilePath.Parse(saved))`.
4. Downloads and verifies the content, copies files and moves a folder with progress.

### Run

```powershell
dotnet run --project HybridFileStorage.Console
```

### Expected output

```
starting
completed:Hello, HybridFileStorage!
```

## 4. Partitional.ConsoleApp

Demonstrates declarative PostgreSQL table partitioning with scheduled migrations and cleanup.

### What it does

1. Configures a `customer` table partitioned by list (`country`, `city`).
2. Defines migration schedules for RU (Moscow, Samara), USA (Alabama, New York), FR (Paris, Lyon, Bordeaux).
3. Runs `partition.MigrateAsync()` to create physical partitions.
4. Lists created partitions for the next 3 days.

### Run

```powershell
# 1. Ensure PostgreSQL is running
docker compose up -d db

# 2. Run (uses hardcoded conn string)
dotnet run --project Partitional.ConsoleApp
```

### Expected output

```
Hello, Partitional.PostgreSql!
list of parts:
customer_20260701
customer_RU_Moscow_20260701
...
Successfully: True
```
