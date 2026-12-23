# In-memory and PostgreSQL delivery

[← Samples Quick Start](README.md) · [Русский](Outbox-ru.md)

## 8. InMemoryOutbox.ConsoleApp

Demonstrates the same publish → consume pipeline as `PgOutbox.ConsoleApp`, but the outbox lives in process memory — no database, no Docker, no connection string.

### What it does

1. Registers the in-memory provider with `AddSaOutboxUsingInMemory(...)`.
2. Publishes 4 messages across two tenants.
3. A `PrintConsumer` receives them in batches and acknowledges each message with `Ok()`.
4. Waits for all 4 acknowledgements, then shuts the host down.

The consumers do not know which provider is behind them: swapping `AddSaOutboxUsingInMemory` for `AddSaOutboxUsingPostgreSql` is the only change needed for the durable version.

### Run

```powershell
dotnet run --project InMemoryOutbox.ConsoleApp
```

### Expected output

```
In-memory Outbox — no database, no Docker.
info: InMemoryOutbox.PrintConsumer[1]
      [print] tenant 1 #1: 01 — Hi from tenant 1
      ...
All messages delivered. The store lives in process memory only — restart loses it.
```

## 5. PgOutbox.ConsoleApp

Demonstrates the Outbox pattern for reliable message publishing with PostgreSQL-backed outbox storage.

### What it does

1. Registers two consumer groups: `Group1Consumer` (every 5s, single iteration) and `RndConsumer` (every 25s, max 2 attempts).
2. Publishes 3 initial messages for tenant 1.
3. Background service continuously publishes random messages for tenants 1–3.
4. Consumers handle messages with various outcomes: Ok, Retry, Postpone, Warn, Abort, Error.

### Run

```powershell
# 1. Ensure PostgreSQL is running
docker compose up -d db

# 2. Run
dotnet run --project PgOutbox.ConsoleApp
```

### Expected output

```
Hello, Pg Outbox!
--- Group1Consumer : 1 ---
2026-07-01T... #123: Hi 1 [Ok]
2026-07-01T... #124: Hi 2 [Ok]
2026-07-01T... #125: Hi 3 [Ok]
--- RndConsumer : 1 ---
...
```
