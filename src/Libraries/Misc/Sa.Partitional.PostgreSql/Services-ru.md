# Вызов сервисов партиционирования

[← Sa.Partitional.PostgreSql](Readme-ru.md) · [English](Services.md)

## Ключевые типы

### <a name="api-manager"></a>IPartitionManager

Главная точка входа для программного управления партициями:

```csharp
public interface IPartitionManager
{
    Task<PartitionMigrationResult> MigrateAsync();
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken ct);
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken ct = default);
    Task EnsurePartsAsync(string tableName, DateTimeOffset periodStart, StrOrNum[] partValues, CancellationToken ct = default);
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken ct = default);
    Task<int> CleanAsync();
    Task<int> CleanAsync(CancellationToken ct);
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken ct = default);
}
```

- [`MigrateAsync()`](#api-manager) — предварительное создание всех отсутствующих партиций на сегодня + окно вперёд
- [`MigrateAsync(dates[])`](#api-manager) — предварительное создание только для конкретных дат
- [`EnsurePartsAsync()`](#api-manager) — гарантировать существование конкретной партиции (создаёт при необходимости). Завершается, когда партиция существует, а ошибки сообщает исключением; `bool` больше не возвращается, потому что промах кэша — не ошибка

### <a name="api-migration"></a>IPartitionMigrationService

Сервис, стоящий за `IPartitionManager`; его можно получить напрямую, чтобы дождаться уже идущего прогона:

```csharp
public interface IPartitionMigrationService
{
    CancellationToken OnMigrated { get; }
    Task<PartitionMigrationResult> MigrateAsync();
    Task<PartitionMigrationResult> MigrateAsync(CancellationToken ct);
    Task<PartitionMigrationResult> MigrateAsync(DateTimeOffset[] dates, CancellationToken ct = default);
    Task<bool> WaitMigrationAsync(TimeSpan timeout, CancellationToken ct = default);  // true = завершено, таймаут = false
}
```

Миграция по расписанию и вызов `MigrateAsync()` возвращают `Busy`, если истекло время ожидания блокировки. Вызов с датами ждёт до получения блокировки или отмены.
При `Completed` поле `ExecutedBatches` содержит число выполненных пакетов DDL. При `TimedOut` часть изменений уже могла попасть в БД.
Отмена вызывающим кодом приводит к `OperationCanceledException` и при ожидании, и при выполнении.

- `OnMigrated` — **одноразовый** сигнал: после первой завершённой миграции он остаётся сработавшим, то есть отвечает на вопрос «миграция завершалась когда-нибудь», а не «идёт ли она сейчас».

### <a name="api-cleanup"></a>IPartitionCleanupService

```csharp
public interface IPartitionCleanupService
{
    Task<int> CleanAsync(CancellationToken ct);          // старше DropPartsAfterRetention
    Task<int> CleanAsync(DateTimeOffset toDate, CancellationToken ct);
}
```

Очистка затрагивает диапазоны с `to_date <= cutoff`. Режим `Drop` удаляет партиции, `Archive` переносит их в `ArchiveSchemaName`. Если у непосредственного родителя есть DEFAULT, обычный DETACH требует блокировки ACCESS EXCLUSIVE на родителе. В остальных случаях используется DETACH CONCURRENTLY.

### PgPartBy

Стратегия партиционирования с тремя предопределёнными значениями. И имя, и покрываемый диапазон считаются по календарю **UTC**:

| Значение | Формат имени | Пример | Диапазон |
|----------|-------------|--------|---------|
| `PgPartBy.Day` | `y{YYYY}m{MM}d{DD}` | `events__y2026m06d26` | StartOfDay → +1 день |
| `PgPartBy.Month` | `y{YYYY}m{MM}` | `events__y2026m07` | StartOfMonth → +1 месяц |
| `PgPartBy.Year` | `y{YYYY}` | `events__y2026` | StartOfYear → +1 год |

Дополнительные фабричные методы:
```csharp
PgPartBy.FromRange(PartByRange.Day);   // из PartByRange enum (fallback — Day)
PgPartBy.FromPartName("root");         // из строки имени партиции; null/неизвестное => Part.Root
```

## Соглашения об именовании

Партиции следуют предсказуемым паттернам именования (разделитель по умолчанию `"__"`):

| Компонент | Паттерн | Пример |
|-----------|---------|--------|
| Range (день) | `{table}{sep}y{YYYY}m{MM}d{DD}` | `events__y2026m06d26` |
| Range (месяц) | `{table}{sep}y{YYYY}m{MM}` | `events__y2026m07` |
| Range (год) | `{table}{sep}y{YYYY}` | `events__y2026` |
| List (вложенный) | `{table}{sep}{val1}{sep}{val2}` | `orders__RU__Moscow` |
| List + range-лист | `{table}{sep}{val1}...{sep}y{YYYY}m{MM}d{DD}` | `orders__RU__y2026m06d26` |
| Кэш-таблица | `{table}{sep}{postfix}` | `events__part$` |
| Catch-all | `{table}{sep}def$` | `orders__def$` |

**Ограничения и гарантии:**

- Идентификаторы должны укладываться в **63 байта** UTF-8, а не в 63 символа. `Build()` отвергает слишком длинные имена схемы, root-таблицы и кэш-таблицы; слишком длинное имя партиции падает при генерации DDL (значения ключей известны только тогда).
- Значение ключа не должно содержать разделитель: иначе `["a__b"]` и `["a", "b"]` схлопнутся в одно имя таблицы.
- Все идентификаторы и литералы цитируются и экранируются, поэтому ключ с `"` или `'` не может закрыть их и дописать SQL.
- Схемы автоматически создаются через `CREATE SCHEMA IF NOT EXISTS`.
- Детские партиции используют `PARTITION OF parent FOR VALUES FROM (...) TO (...)` (range) или `FOR VALUES IN (...)` (list). Границы range — числа для `bigint`-ключа и timestamp/date-литералы для соответствующего типа.
- После создания каждой range-партиции в кэш-таблицу пишется строка (`id`, `root`, `part_values`, `part_by`, `from_date`, `to_date`). Вставка — upsert (`ON CONFLICT (id) DO UPDATE`), поэтому партиция, пересозданная на дату, чья прошлая версия была заархивирована, снова видна кэшу и очистке (`archived` сбрасывается в `FALSE`).

### Как уложить идентификаторы в 63 байта

Имя партиции — это `root + разделитель + значения + разделитель + range-суффикс`. Сообщение об
ошибке раскладывает его по частям, показывает, на сколько байт превышен лимит, и перечисляет рычаги:

| Рычаг | Что уменьшает |
|---|---|
| `WithPartSeparator("_")` | каждый разделитель во всех именах партиций |
| короткое имя root-таблицы | все имена партиций и кэш-таблицу |
| короткие значения ключей (например, числовые tenant id) | вклад значений |
| `WithPartTablePostfix("meta$")` | **только** имя кэш-таблицы, не имена партиций |

Практика: для list-ключей предпочитайте числовые id длинным строкам, держите имена таблиц
короткими и не строите глубокую иерархию из длинных значений. Имя, которое библиотека *выводит
сама* (backup при adoption `{table}{sep}backup$` и замены архивных копий `{name}{sep}prev$N`),
обрезается под собственный суффикс; любое имя, собранное из объявленного имени таблицы и значений
ключа, молча не обрезается — она падает с разбивкой по байтам.

#### Коллбек на превышение

Если значения сократить нельзя, задайте замену имени через `WithLongPartitionName`. Коллбек
вызывается **только** когда обычное имя превышает 63 байта — короткие имена не переписываются:

```csharp
using System.Security.Cryptography;
using System.Text;

schema.AddTable("orders", /* ... */)
    .PartByRange(PgPartBy.Day, "created_at")
    .WithLongPartitionName(ctx =>
    {
        string token = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(ctx.IdealName)))[..26].ToLowerInvariant();

        return $"{ctx.RootTableName}__h${token}"
             + (ctx.RangeSuffix is null ? string.Empty : $"__{ctx.RangeSuffix}");
    });
```

- Вызывается и для промежуточных list-уровней, и для `DEFAULT`-партиций (`ctx.IsDefaultPartition`).
- Должен быть чистой функцией: одинаковый контекст → одинаковое имя на всех хостах и после рестарта.
- Результат — голое имя не длиннее 63 байт UTF-8; библиотека это проверяет.
- Уникальность — ответственность коллбека. Обычно хешируют `ctx.IdealName`; учтите, что при
  длинном root имя с префиксом может не влезть — тогда используйте `p_<hash>`.
- Имя кэш-таблицы не меняется — для него есть `WithPartTablePostfix`; само имя root заменить нельзя.
