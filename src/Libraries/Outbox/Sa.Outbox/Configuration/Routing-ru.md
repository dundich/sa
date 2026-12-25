# Тенанты и типы сообщений

[← Конфигурация](Readme-ru.md) · [English](Routing.md)

## Мультитенантность

Арендатор задаётся выбором **одного** из режимов ниже — они взаимоисключающие,
поэтому в одной регистрации используется лишь одна цепочка.

```csharp
// Режим 1: фиксированный список ID арендаторов
.WithTenants((_, ts) => ts.WithTenantIds(1, 2, 3))
```

```csharp
// Режим 2: автодетект арендаторов из сообщений в рантайме
.WithTenants((_, ts) => ts.WithAutoDetect())
```

Сам детектор — забота провайдера: пакет-провайдер поставляет свой (PostgreSQL читает колонку
арендатора из таблицы сообщений), а собственный подключается на уровне провайдера —
`AddOutboxProvider(..., p => p.WithTenantDetector<MyDetector>())`, см.
[`PlugServices/Readme-ru.md`](../PlugServices/Readme-ru.md). Параллелизм по арендаторам — это настройка
консьюмер-группы, а не источника арендаторов: `WithPerTenantMaxDegreeOfParallelism(3)` (или
`WithTenantMaxParallelism()` — один воркер на ядро) у `OutboxConsumerSettingsBuilder`.

> **Примечание:** `WithTenantIds`, `WithTenantSource` и `WithTenantProvider` все
> помечают источник арендаторов как авторитетный, отключая автодетект внутри
> (эквивалент добавления `.WithNoAutoDetect()`). Любой из них можно сочетать с
> параллелизмом по арендаторам на уровне консьюмера, но никогда — с цепочкой автодетекта выше. Как только
> любой из них вызван, ветка автодетекта через plug-сервис пропускается и
> переданный список/источник/провайдер используется без изменений.
>
> Два режима взаимоисключающие и проверяются на этапе конфигурации: вызов
> `WithAutoDetect()` после любого из них бросит <c>InvalidOperationException</c> вместо
> тихого игнорирования явного источника. Выберите один режим на регистрацию.

## Метаданные сообщений

```csharp
// Вариант 1: явный partName и резолвер PayloadId
options.AddMetadata<MyMessage>(partName: "orders", getPayloadId: m => m.Id);

// Вариант 2: вывод из IOutboxPublishable
options.AddMetadata<MyMessage>();

// Вариант 3: также задать trace id на каждое сообщение
options.AddMetadata<MyMessage>(
    partName: "orders",
    getPayloadId: m => m.Id,
    getTraceId: m => m.TraceId);
```

`trace_id` идентифицирует трейс, в котором опубликовано сообщение, от начала до конца. Он
резолвится для каждого сообщения сначала из `getTraceId`, затем из `IOutboxPublishable.GetTraceId()`,
затем из trace id текущей activity (см. *OpenTelemetry* ниже); сообщение, не задавшее ничего из
этого, получает `Guid` v7, сгенерированный при публикации. Поэтому сообщения, опубликованные вместе
внутри одной activity, делят её trace id, и `GetByTraceIdAsync` вернёт их все; задавайте id на
каждое сообщение, если нужно значение, уникальное для одного сообщения. `PublishBatchAsync` возвращает число принятых сообщений.
`PublishBatchDetailedAsync` возвращает определённый для каждого подготовленного входа trace id. Id
сохраняется вместе с сообщением, доступен как `IOutboxContext.TraceId` при доставке и может быть
найден через `IPgOutboxMessageTracker.GetByTraceIdAsync` в провайдере PostgreSQL.

Один интерфейс поддерживает явный TraceId для одиночной и пакетной публикации.

```csharp
IOutboxMessagePublisher publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
await publisher.PublishAsync(order, tenantId: 1,
    options: new(TraceId: myTrace), cancellationToken: ct);
```

Параметры также принимают `Context` транзакции. Явный TraceId применяется ко всем сообщениям вызова.
