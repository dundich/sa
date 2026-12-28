# Sa.Partitional.PostgreSql

[0.23 · LIST / RANGE / HASH · PreCreate · Retention · PlanCleanupAsync](Retention.md)

[English](Readme.md)

Библиотека декларативного партиционирования таблиц PostgreSQL для .NET 10 — поддерживает **range** (день / месяц / год), **list** и **hash** партиционирование с автоматической миграцией, планировщиком очистки и in-memory кэшированием.

[Выбор LIST и RANGE](Layouts-ru.md) · [План, статистика и очистка](Cleanup-ru.md)

## HASH по составному ключу

Внутри AddSchema задайте число партиций и порядок колонок.

```csharp
schema.AddTable("files_index", "tenant_id int", "path text", "version uuid")
    .PartitionByHash(16, "tenant_id", "path")
    .WithFillFactor(80);
```

При вызове `MigrateAsync(ct)` библиотека создаёт все 16 партиций одним пакетом независимо от дат.
Первичный ключ включает первую объявленную колонку и все колонки HASH без повторений.
В примере это `(tenant_id, path)`. Повторный запуск проверяет ключ и число партиций.
Для изменения этих параметров нужно перенести данные в новую таблицу.

HASH применяется к корню новой таблицы. Ветки LIST, RANGE, DEFAULT и AdoptTable с ним несовместимы.
Очистка по времени пропускает такие таблицы. Для обычной таблицы создайте её отдельно без вызова PartitionByHash.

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
            .PartitionByRange("created_at", PgPartBy.Day))));
```

`ForwardDays = 3` означает сегодня и два следующих дня. После первого прохода проверьте дерево в PostgreSQL.

```sql
SELECT relid FROM pg_partition_tree('public.events'::regclass);
```

Для деления по времени используйте range. Добавьте list, если нужны отдельные ветви для тенантов. Перед включением очистки решите, архивировать старые данные или удалять их.

## LIST без временных разделов

Для справочника или каталога файлов можно завершить дерево на последнем уровне LIST.


```csharp
schema.AddTable("files", "path text", "tenant_id int")
    .PartitionByList("tenant_id")
    .WithBranches([42]);

await manager.MigrateAsync(ct);
await manager.EnsureListAsync("files", [100], ct);
```

Ключ таблицы включает `path` и `tenant_id`. Библиотека не добавляет `created_at`.
Можно задать несколько уровней LIST и `WithDefaultPartition()`. Передайте одно значение на уровень.
Миграция создаёт ветку один раз за запуск независимо от временного окна. Очистка по дате пропускает
эти таблицы. Временную ось задавайте явно.
Используйте новую таблицу при смене структуры существующего дерева.

## Оглавление

- [Подключение БД и изоляция модулей](Registration-ru.md)
- [Ключи партиций и подключение готовой таблицы](Strategies-ru.md)
- [Кеширование, миграция и очистка](Maintenance-ru.md)
- [Описание схем и таблиц](Tables-ru.md)
- [Вызов сервисов партиционирования](Services-ru.md)
- [Устройство модуля](Architecture-ru.md)

## Репозиторий без фоновых задач

`services.AddSaPartitionRepository("files")` регистрирует именованный `IPartRepository` и построитель SQL.
Подключите логирование и общий источник PostgreSQL или укажите отдельный источник через `.AddDataSource(...)`.
Для описания таблиц используйте возвращённый `IPartitionBuilder`. Регистрация не запускает миграции и очистку.
Ключ модуля должен быть уникальным. Имя `default` зарезервировано. Для расширения используйте `ConfigureSaPartitional`.

## Лицензия

MIT

[PostgreSQL catalogs and migration / Переход на каталоги PostgreSQL](Catalog.md)

## DDL в транзакции приложения

`PartitionDdl` генерирует SQL для одного корня RANGE или HASH. Передавайте доверенные определения
полей через `ITableBuilder`. Выполните `CreateRootSql()`, затем для RANGE вызывайте
`CreateRangeSql(date)`. Запрос `CompletedRangesSql()` принимает `@cutoff` в секундах Unix
и `@limit`. Перед выполнением `DropRangeSql(date, cutoff)` приложение определяет безопасный
срок очистки. Удаление проверяет границу периода и принадлежность партиции под блокировкой.
