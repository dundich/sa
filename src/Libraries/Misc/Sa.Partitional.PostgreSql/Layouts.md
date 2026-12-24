# Choose a partition layout

[← Sa.Partitional.PostgreSql](Readme.md) · [Русский](Layouts-ru.md)

Use LIST to isolate tenants. For time-based retirement, put RANGE last. To keep a path unique within a tenant, keep `(tenant_id, path)` in a LIST catalog. The RANGE table key also includes its time column.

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

- `files` gets one leaf per tenant without a date column. With two LIST levels, `[42, 1]` describes one path. `[42]` and `[100]` describe two single-level branches.
- `events` gets today plus the next seven UTC days. `PreCreate(0)` creates only the current period.
- `audit` gets this month plus two more for each tenant. A month qualifies for archival 90 days after its end. `ForActiveBranches` restricts future periods to active branches.

## Provision a missing branch

```csharp
var manager = host.Services.GetRequiredService<IPartitionManager>();
await manager.MigrateAsync(ct);
await manager.EnsureListAsync("public.files", [101], ct);
await manager.EnsureRangeAsync("public.audit", DateTimeOffset.UtcNow, [101], ct);
await manager.MigrateAsync("public.events", ct);
```

When upgrading, replace branch declarations using `AddMigration` with `WithBranches`. Specify `ThenByRange` explicitly for existing trees with daily leaves. Registration changes do not migrate existing data. Next, [preview and report cleanup](Cleanup.md).
