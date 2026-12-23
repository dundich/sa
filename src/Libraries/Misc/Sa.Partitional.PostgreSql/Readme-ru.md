# Sa.Partitional.PostgreSql

[English](Readme.md)

Библиотека декларативного партиционирования таблиц PostgreSQL для .NET 10 — поддерживает **range** (день / месяц / год) и **list** партиционирование с автоматической миграцией, планировщиком очистки и in-memory кэшированием.

## Установка

```bash
dotnet add package Sa.Partitional.PostgreSql
```

## Требования

- **.NET 10**, совместима с Native AOT.
- Транзитивные зависимости: `Sa.Data.PostgreSql` (обёртка Npgsql со стратегией повторов), `Sa.Schedule` (фоновые задачи).
- **Логирование должно быть доступно из DI** — репозиторий и сервис миграции принимают `ILogger<T>`. Хосты ASP.NET Core и Worker предоставляют его из коробки; для голого `ServiceCollection` нужен `services.AddLogging()`.

## Создание дневных партиций

Задайте в `PG_CONNECTION` подключение к тестовой БД с правом создавать таблицы. Запустите приложение с этой регистрацией. Автоматическую очистку пока оставьте выключенной.

```csharp
using Sa.Partitional.PostgreSql;

builder.Services.AddSaPartitional(pg => pg
    .WithConnectionString(Environment.GetEnvironmentVariable("PG_CONNECTION")!)
    .WithMigration(m =>
    {
        m.AsBackgroundJob = true;
        m.ForwardDays = 3;
    })
    .WithTables((_, tables) => tables.AddSchema("public", schema =>
        schema.AddTable("events", "id bigint NOT NULL", "created_at bigint NOT NULL")
            .PartByRange(PgPartBy.Day, "created_at")
            .AddMigration())));
```

`ForwardDays = 3` означает сегодня и два следующих дня. После первого прохода проверьте дерево в PostgreSQL.

```sql
SELECT relid FROM pg_partition_tree('public.events'::regclass);
```

Для деления по времени используйте range. Добавьте list, если нужны отдельные ветви для тенантов. Перед включением очистки решите, архивировать старые данные или удалять их.

## Оглавление

- [Подключение БД и изоляция модулей](Registration-ru.md)
- [Ключи партиций и подключение готовой таблицы](Strategies-ru.md)
- [Кеширование, миграция и очистка](Maintenance-ru.md)
- [Описание схем и таблиц](Tables-ru.md)
- [Вызов сервисов партиционирования](Services-ru.md)
- [Устройство модуля](Architecture-ru.md)

## Лицензия

MIT
