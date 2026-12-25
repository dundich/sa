# Ключи, запись и ограничения

[← Sa.Outbox.Redis](Readme-ru.md) · [English](Streams.md)

## Ключи

| Ключ | Тип | Назначение |
|---|---|---|
| `sa:outbox:stream:{tenant}:{part}:{type}` | stream | журнал сообщений одного `(tenant, part, тип payload)` |
| `sa:outbox:tenants` | set | идентификаторы тенантов, зарегистрированных перед публикацией |

Сама consumer group ключом не является: она живёт внутри stream, а её имя — это consumer group id,
переданный в `AddBatchConsumerSingleton`/`AddBatchConsumer`. Новая группа ничего не стоит: она читает тот же
журнал со своим курсором.

## Публикация: алгоритм

```
PublishBatchAsync<TMessage>(messages, tenantId)
  1. метаданные: part (AddMetadata<TMessage>) + PayloadId + CreatedAt = TimeProvider.GetUtcNow()
  2. ключ stream = sa:outbox:stream:{tenantId}:{part}:{typeof(TMessage).Name}
  3. SADD sa:outbox:tenants {tenantId}
  4. XADD каждого сообщения (один пайплайн IBatch, не MULTI/EXEC)
       i = PayloadId, t = typeof(TMessage).FullName, c = CreatedAt мс, p = сериализованный payload
  5. обрезка retention (если включена): с троттлингом на stream, см. «Обрезка»
```

1. `IOutboxMessagePublisher` берёт part и payload id из метаданных, зарегистрированных через
   `AddMetadata<TMessage>`; `CreatedAt` — из `TimeProvider`.
2. Единица порядка — stream: один stream на `(tenant, part, тип payload)`. Identity типа — **простое**
   имя (`typeof(T).Name`, как `OutboxMessageFilter.PayloadType`). Два типа из разных namespace с
   одинаковым простым именем попадут в один stream — дайте им разные имена или разные part-ы.
3. После сериализации провайдер добавляет тенанта в set `tenants`, который читает
   `IOutboxTenantDetector`. При ошибке регистрации провайдер не отправляет сообщения.
4. Каждое сообщение отправляется отдельной командой `XADD` через `IBatch`. При частичном
   сбое потребители смогут обнаружить тенанта. Если все записи завершатся ошибкой или
   публикация отменится после регистрации, тенант может остаться без сообщений.
5. Если retention включён, stream обрезается сразу после батча с учётом троттлинга `TrimInterval`.
   Обрезка никогда не трогает pending- и ещё не доставленные записи.

Отмена до отправки `IBatch` останавливает публикацию. После отправки провайдер дожидается
результатов всех `XADD`. Отмена очистки не меняет число записанных сообщений.

Контекст публикации **не** поддерживается: `InsertBulk(..., context)` бросает
`NotSupportedException`, а не молча теряет транзакцию вызывающего. `PublishBatchAsync` возвращает число
добавленных записей.

## Ограничения

- Обрезка встроена в публикацию и работает по stream; stream, который перестал получать публикации,
  не обрезается (он и не растёт). Обрезка не удаляет записи, нужные группе, но не заменяет
  `maxmemory` как жёсткий верхний предел.

- Нет контекста/транзакции публикации (см. выше).
- Тайминг повторов грубый: упавшее или отложенное сообщение доставляется повторно через
  `PendingClaimIdle`, а не через задержку, переданную в `Postpone`/`Retry`. Каждый захват также
  расходует бюджет `MaxDeliveryAttempts` провайдера, включая отложенные сообщения.
- Доставка at-least-once: запись, простаивавшая дольше `PendingClaimIdle` во время выполнения батча,
  будет доставлена повторно. Consumer-ы должны быть идемпотентны.
- Порядок — в пределах stream, то есть `(tenant, part, тип payload)`, не глобальный.
