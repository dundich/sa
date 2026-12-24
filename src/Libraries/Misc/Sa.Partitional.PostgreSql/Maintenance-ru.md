# Кеширование, миграция и очистка

[← Sa.Partitional.PostgreSql](Readme-ru.md) · [English](Maintenance.md)

## Настройки через код — полный перечень

Ниже перечислены все свойства трёх типов настроек с комментариями и значениями по умолчанию.

### <a name="partcache"></a>PartitionCacheSettings — кэш метаданных партиций

После успешного Ensure ключ хранится в памяти модуля. При промахе библиотека проверяет путь в системных каталогах PostgreSQL.

| Свойство | По умолчанию | Описание |
|----------|-------------|----------|
| `MaxEnsuredEntries` | `4096` | Лимит ключей на модуль. Первыми вытесняются самые старые. |
| [`CacheTtl`](#partcache) | `5 мин` | Сколько загруженный снимок остаётся пригодным. Дедлайн проверяется на чтении, поэтому кэш не держит фоновых таймеров. |

```csharp
.AddPartCache(b => b.Configure((_, opts) =>
{
    opts.CacheTtl = TimeSpan.FromMinutes(5);     // обновлять каждые 5 минут
}))
```

### <a name="migration"></a>PartitionMigrationSettings — авто-миграция (пре-создание)

Фоновая задача, которая заранее создаёт будущие партиции, чтобы INSERT не блокировался на создании таблицы.

| Свойство | По умолчанию | Описание |
|----------|-------------|----------|
| [`ForwardDays`](#migration) | `2 дня` | Сколько календарных дней создавать на каждом тике, начиная с сегодняшнего. Установите `3` для уверенности, что завтрашний трафик не столкнётся с отсутствующей партицией. Допустимо от 1 до 3660 (опечатка иначе попросит десятки тысяч таблиц). |
| [`AsBackgroundJob`](#migration) | `false` | Запускать как hosted service (`true`) или только вручную через [`IPartitionMigrationService`](Services-ru.md#api-migration)? |
| [`MigrationJobName`](#migration) | `"Migration job"` | Имя задачи в логах и планировщике. При наличии нескольких модулей рекомендуется уточнить: `"Migration job [outbox]"`. |
| [`ExecutionInterval`](#migration) | `~4 ч ± джиттер` | Интервал между тиками миграционной задачи. Джиттер до 59 минут предотвращает thundering-herd при рестарте нескольких инстансов. |
| [`WaitMigrationTimeout`](#migration) | `3 сек` | Сколько ждать мьютекс миграции. Если занято — тик пропускается (возврат `Busy`), следующий тик попробует снова. Не ставит в очередь. |
| [`RunTimeout`](#migration) | `10 сек` | Лимит времени одного прогона, считая с момента получения мьютекса. Стоит держать меньше `HostOptions.ShutdownTimeout` (30 с по умолчанию). DDL идемпотентен, поэтому прерванный прогон безопасно добьётся следующий тик. |

```csharp
.AddPartMigrationSchedule(b => b.Configure((_, opts) =>
{
    opts.ForwardDays = 3;                          // 3 дня вперёд
    opts.AsBackgroundJob = true;                   // запустить фоново
    opts.MigrationJobName = "Migration job [outbox]";
    opts.ExecutionInterval = TimeSpan.FromHours(4);
    opts.WaitMigrationTimeout = TimeSpan.FromSeconds(3);
    opts.RunTimeout = TimeSpan.FromSeconds(10);
}))
```

### <a name="cleanup"></a>PartitionCleanupSettings

[DropAfter, ArchiveAfter, CleanAsync, PlanCleanupAsync, GetStatisticsAsync](Retention.md)

Срок задаётся только для конкретной таблицы. Без политики данные хранятся бессрочно.
