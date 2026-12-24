# Как выбрать дерево партиций

[← Sa.Partitional.PostgreSql](Readme-ru.md) · [English](Layouts.md)

Для удаления клиента целиком используйте LIST. Для удаления по времени добавьте RANGE последним уровнем. Если нужна глобальная уникальность пути внутри тенанта, сохраните ключ `(tenant_id, path)` в LIST-каталоге. Ключ RANGE-таблицы включает и столбец времени.

```csharp
using Sa.Partitional.PostgreSql;

builder.Services.AddSaPartitional(pg => pg
    .WithConnectionString(connectionString)
    .WithTables((_, tables) => tables.AddSchema("public", schema =>
    {
        schema.AddTable("files", "path text", "tenant_id int")
            .PartitionByList("tenant_id")
            .WithBranches([42], [100]);

        schema.AddTable("events", "id bigint", "created_at timestamptz")
            .PartitionByRange("created_at", PgPartBy.Day)
            .PreCreate(7)
            .DropAfter(TimeSpan.FromDays(30));

        schema.AddTable("audit", "id bigint", "tenant_id int", "recorded_at timestamptz")
            .PartitionByList("tenant_id")
            .ThenByRange("recorded_at", PgPartBy.Month)
            .PreCreate(2)
            .ArchiveAfter(TimeSpan.FromDays(90))
            .ToSchema("archive")
            .WithBranches([42], [100]);
    })));
```

- `files` получает по листу на тенанта без столбца даты. Для двух уровней LIST путь `[42, 1]` задаёт одну ветку. `[42]` и `[100]` задают две ветки одного уровня.
- `events` получает сегодня и семь следующих дней по UTC. `PreCreate(0)` оставляет только текущий период.
- `audit` получает текущий месяц и два следующих на каждого тенанта. Архивация возможна, когда с конца месяца прошло 90 дней. `ForActiveBranches` ограничивает создание будущих разделов активными ветками.

## Создать недостающую ветку

```csharp
var manager = host.Services.GetRequiredService<IPartitionManager>();
await manager.MigrateAsync(ct);
await manager.EnsureListAsync("public.files", [101], ct);
await manager.EnsureRangeAsync("public.audit", DateTimeOffset.UtcNow, [101], ct);
await manager.MigrateAsync("public.events", ct);
```

При обновлении замените `AddMigration` для веток на `WithBranches`. Явно укажите `ThenByRange` для старых деревьев с дневными листьями. Изменение регистрации не переносит существующие данные. Далее — [план и отчёт очистки](Cleanup-ru.md).
