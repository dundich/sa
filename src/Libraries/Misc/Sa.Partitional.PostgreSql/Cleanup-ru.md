# Очистка — план, лимиты и результат

[← Sa.Partitional.PostgreSql](Readme-ru.md) · [English](Cleanup.md)

Начните с [таблиц из примера](Layouts-ru.md). Без `DropAfter` или `ArchiveAfter` данные сохраняются. Очистка по дате пропускает чистый LIST. План можно получить и при выключенном фоновом задании.

## 1. Посмотрите план и размеры

```csharp
using Sa.Partitional.PostgreSql;

const string table = "public.events";
await foreach (var item in manager.PlanCleanupAsync(table, ct))
    Console.WriteLine($"{item.Partition} {item.Action} {item.Bytes} {item.Reason}");

var stats = await manager.GetStatisticsAsync(table, ct);
Console.WriteLine($"{stats.PartitionCount} {stats.DataBytes} {stats.IndexBytes}");
Console.WriteLine($"{stats.Blocked} {stats.EligibleBytes} {stats.Oldest}");
```

`Drop` удаляет лист, `Archive` переносит его в другую схему. `Blocked` означает отказ проверки, `Skip` — пропуск по указанной причине. `Bytes` может быть неизвестен. `EligibleBytes` оценивает объём до лимитов запуска. Статистика может повторно вызвать проверки.

План и очистка проверяют имена диапазона, дочерних HASH-партиций, индексов и принадлежащих таблицам последовательностей. При `ArchiveCollisionMode.Fail` занятое имя даёт `Blocked` с причиной `archive_collision`. Такой период не расходует лимит и не входит в `EligibleBytes`.

При `RenameExisting` очистка переименует предыдущую копию и её индексы в `{имя}{разделитель}prev$N`, только если метка в комментарии таблицы подтверждает OID, исходный корень, ветку и период, а HASH-дерево цело. Посторонние объекты и старые архивы без метки `sa-archive1` блокируют перенос. Проверьте их вручную и освободите занятые имена перед повторной попыткой. План ничего не переименовывает.

Очистка проверяет конфликты и подбирает свободные имена до захвата `ACCESS EXCLUSIVE` на рабочем родителе. Под блокировкой она повторно сверяет каталог и проверяет условия удаления. Обычный `DETACH PARTITION`, перенос дерева, запись метки и удаление строки рабочего реестра выполняются в одной транзакции. При ошибке откатываются и переименования. Тайм-аут 80 мс ограничивает ожидание каждой блокировки. Время её удержания может быть больше.

## 2. Задайте пределы при регистрации

```csharp
pg.WithCleanup(c =>
{
    c.AsBackgroundJob = false;
    c.MaxPartitionsPerRun = 20;
    c.MaxBytesPerRun = 50L * 1024 * 1024 * 1024;
    c.MaxRunDuration = TimeSpan.FromMinutes(2);
});
```

Все три лимита по умолчанию равны `null`. Удаление и архивация делят один бюджет. При лимите байтов лист неизвестного размера или крупнее остатка пропускается. Лист крупнее всего бюджета будет пропускаться и дальше. Ограничение длительности останавливает запуск новых операций.

## 3. Выполните очистку после проверки

```csharp
var result = await manager.CleanAsync(table, ct);
Console.WriteLine($"{result.Dropped} {result.Archived} {result.Blocked} {result.Skipped}");
Console.WriteLine($"{result.Failed} {result.LimitReached} {result.FreedBytes} {result.Duration}");
```

`FreedBytes` оценивает размер удалённых объектов до DROP. Архив остаётся на диске. При исключении частичный отчёт доступен через `PartitionCleanupResult.FromException(ex)`. Для единого бюджета всех таблиц используйте `CleanAsync(ct)` один раз. Каждый адресный вызов начинает отдельный запуск.

Свою проверку подключите через `.GuardWith(guard)`. В `IPartitionCleanupGuard.EvaluateAsync` используйте `context.Transaction` без самостоятельного коммита. При `context.IsPlan` разрешено только чтение. При исполнении проверьте условия заново в транзакции с DDL.

## Конкурентное отсоединение перед удалением

Для диапазонов с `DropAfter` без проверок `Guard` можно уменьшить блокировки рабочей таблицы во время очистки.

```csharp
pg.WithCleanup(c =>
{
    c.RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently;
    c.DropDelay = TimeSpan.FromSeconds(5);
});
```

По умолчанию действует прежний `PartitionRetirementStrategy.Drop`. При выборе
`DetachConcurrently` пауза по умолчанию составляет пять секунд на диапазон.
`TimeSpan.Zero` разрешает удаление сразу после отсоединения. Архивирование и диапазоны
с локальным или глобальным `IPartitionCleanupGuard` сохраняют транзакционные проверки
и прежнюю DDL. Режим не меняет отдельный генератор `PartitionDdl.DropRangeSql`.

Для самостоятельных RANGE без Guard и политики хранения вызовите
`PartitionDdl.DetachCompletedRangesAsync(database, cutoff, limit, dropDelay, cancellationToken)`.
Передайте границу UTC и лимит удалений. Метод сам открывает сеансы и возобновляет прерванные операции.

Нужны PostgreSQL 14+, соединение с закреплённой сессией вне внешней транзакции,
право на DDL и создание служебной таблицы в схеме. При DEFAULT у родителя
очистка возвращает `Blocked` с причиной `default_partition`. Ограничения описаны
в [ALTER TABLE](https://www.postgresql.org/docs/15/sql-altertable.html).

1. Очистка проверяет диапазон и записывает намерение в `__sa_partition_retirements`.
   `PlanCleanupAsync` ничего не создаёт и не изменяет.
2. Команда `DETACH PARTITION CONCURRENTLY` выполняется отдельно. Отсоединённая таблица
   уже недоступна через родителя, но занимает место до `DROP TABLE`.
3. Исполнитель сохраняет срок удаления по часам сервера. Во время паузы он удерживает
   соединение и сессионную advisory-блокировку, без открытой транзакции.
   Конкурентные исполнители в этой базе получают `Blocked` с причиной `retirement_busy`.
4. Под блокировкой отсоединённой таблицы исполнитель повторно проверяет OID, метку
   владения и структуру дерева. Удаление и очистка обеих служебных записей атомарны.
   Счётчик `Dropped` растёт только после фиксации.

После отмены или перезапуска повторите `CleanAsync` с той же стратегией и политикой.
Фоновое задание сделает это при следующем запуске. Для `pending` выполняется
`FINALIZE`, для `detached` продолжается ожидание до сохранённого срока.
Если срок ещё не был записан, пауза начинается заново. Постороннюю отсоединённую
таблицу и подмену объекта очистка не удаляет. Не изменяйте служебный журнал
вручную и не меняйте стратегию до завершения ожидающих операций.
