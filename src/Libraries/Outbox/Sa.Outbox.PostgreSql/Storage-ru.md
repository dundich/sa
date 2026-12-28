# Таблицы и партиции

[← Sa.Outbox.PostgreSql](Readme-ru.md) · [English](Storage.md)

## Архитектура БД

```
📂 my_outbox (схема)
├── 📄 outbox__msg$      — Исходные сообщения (read-only, BINARY COPY)
├── 📄 outbox            — Очередь задач (read-write, SKIP LOCKED)
├── 📄 outbox__log$      — История доставки (read-only)
├── 📄 outbox__error$    — Перманентные ошибки (read-only)
├── 📄 outbox__type$     — Реестр тип ↔ хеш (read-only)
└── 📄 outbox__offset$   — Смещения групп (advisory lock)
```

### Под капотом

| Механизм | Что решает |
|---|---|
| **`msg_seq` (BIGSERIAL)** | Порядок вставки, назначаемый базой, и **сам** курсор потребления (`__offset$.group_offset_seq`). Денормализован в таблицу задач, чтобы `RETURNING msg_seq` двигал курсор тем же запросом |
| **BINARY COPY** | Максимальная скорость массовой вставки |
| **SKIP LOCKED** | Безопасная конкуренция воркеров за задачи — и только за задачи. На единственной строке курсора «пропустить» означало бы «очередь пуста» при непустом бэклоге |
| **Advisory Locks** | Координация смещений на `(consumer group, tenant)` |
| **Лок публикации** | `pg_advisory_xact_lock` на `(tenant, part)` вокруг COPY — делает порядок `msg_seq` равным порядку коммитов, чтобы курсор `max(msg_seq)` не перескочил ещё коммитящуюся строку |
| PK сообщений | Единственный индекс сообщений создаёт первичный ключ `(msg_seq, tenant_id, msg_part, msg_created_at)`. Он обслуживает выборку по курсору и соединение с очередью задач. PostgreSQL присваивает `msg_seq` при COPY. Сохраняйте CACHE 1 и не сбрасывайте последовательность. |
| **Дневные партиции** | Pruning оставляет опрос на нескольких листьях, а retention — это `DROP PARTITION` (индексы уходят вместе с листом), а не `DELETE` |
| **murmurHash3** | Компактная идентификация типов, кэшированная в `__type$` — см. [`TypeResolve/Readme-ru.md`](TypeResolve/Readme-ru.md) |
| **SqlCacheSplitter** | Дробит крупные многострочные INSERT/UPDATE на чанки до общей `DefaultMaxLen` (1024) — см. [`SqlBuilder/Readme-ru.md`](SqlBuilder/Readme-ru.md) и [`Commands/Readme-ru.md`](Commands/Readme-ru.md) |
