# Доставка в памяти и через PostgreSQL

[← Быстрый старт — примеры](README-ru.md) · [English](Outbox.md)

## 8. InMemoryOutbox.ConsoleApp

Тот же конвейер publish → consume, что и в `PgOutbox.ConsoleApp`, но outbox живёт в памяти процесса — без базы, Docker и connection string.

### Что делает

1. Регистрирует in-memory провайдер через `AddSaOutboxUsingInMemory(...)`.
2. Публикует 4 сообщения для двух тенантов.
3. `PrintConsumer` получает их батчами и подтверждает каждое через `Ok()`.
4. Ждёт подтверждения всех 4 сообщений и останавливает хост.

Консьюмеры не знают, какой провайдер за ними стоит: чтобы перейти на долговечный вариант, достаточно заменить `AddSaOutboxUsingInMemory` на `AddSaOutboxUsingPostgreSql`.

### Запуск

```powershell
dotnet run --project InMemoryOutbox.ConsoleApp
```

### Ожидаемый вывод

```
In-memory Outbox — no database, no Docker.
info: InMemoryOutbox.PrintConsumer[1]
      [print] tenant 1 #1: 01 — Hi from tenant 1
      ...
All messages delivered. The store lives in process memory only — restart loses it.
```

## 5. PgOutbox.ConsoleApp

Демонстрирует паттерн Outbox для надёжной публикации сообщений с PostgreSQL-backed хранением.

### Что делает

1. Регистрирует две consumer группы: `Group1Consumer` (каждые 5с, одна итерация) и `RndConsumer` (каждые 25с, макс 2 попытки).
2. Публикует 3 начальных сообщения для tenant 1.
3. Фоновый сервис непрерывно публикует случайные сообщения для tenants 1–3.
4. Консьюмеры обрабатывают сообщения с разными исходами: Ok, Retry, Postpone, Warn, Abort, Error.

### Запуск

```powershell
# 1. Убедитесь, что PostgreSQL запущен
docker compose up -d db

# 2. Запуск
dotnet run --project PgOutbox.ConsoleApp
```

### Ожидаемый вывод

```
Hello, Pg Outbox!
--- Group1Consumer : 1 ---
2026-07-01T... #123: Hi 1 [Ok]
2026-07-01T... #124: Hi 2 [Ok]
2026-07-01T... #125: Hi 3 [Ok]
--- RndConsumer : 1 ---
...
```
