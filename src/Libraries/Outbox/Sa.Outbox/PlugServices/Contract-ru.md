# Реализация и проверка провайдера

[← PlugServices: точка подключения провайдера](Readme-ru.md) · [English](Contract.md)

## Публичный API

### Возможности

```csharp
[Flags]
public enum OutboxProviderCapabilities
{
    None = 0,
    PublishContext  = 1 << 0,  // InsertBulk(..., context) реально участвует в транзакции вызывающего
    TenantDetection = 1 << 1,  // есть IOutboxTenantDetector, CanDetect может быть true
    LockExtension   = 1 << 2,  // ExtendDelivery осмыслен (продление аренды)
    Postponement    = 1 << 3,  // Postpone/Retry с задержкой соблюдаются провайдером
}
```

Флаги — только декларация для диагностики и валидации. Ядро не меняет поведение по ним, кроме одной проверки: capability `TenantDetection` требует зарегистрированного детектора.

Известные расхождения, которые флаги делают явными: Redis не поддерживает publish-context и игнорирует задержку `Postpone/Retry`.

### Дескриптор

```csharp
public sealed record OutboxProviderDescriptor(
    string Name,
    OutboxProviderCapabilities Capabilities = OutboxProviderCapabilities.None,
    string? Version = null)
{
    public bool Supports(OutboxProviderCapabilities capability);
}
```

`Version` — для логов и диагностики. Если не задана явно, берётся из сборки bulk-writer'а.

### Регистрация

```csharp
// ключ провайдера по умолчанию ("outbox")
public static IServiceCollection AddOutboxProvider(
    this IServiceCollection services,
    OutboxProviderDescriptor descriptor,
    Action<OutboxProviderBuilder> configure);

// явный ключ провайдера — несколько провайдеров в одном контейнере
public static IServiceCollection AddOutboxProvider(
    this IServiceCollection services,
    string providerKey,
    OutboxProviderDescriptor descriptor,
    Action<OutboxProviderBuilder> configure);

public sealed class OutboxProviderBuilder
{
    public OutboxProviderBuilder WithBulkWriter<T>()      where T : class, IOutboxBulkWriter;
    public OutboxProviderBuilder WithDeliveryManager<T>() where T : class, IOutboxDeliveryManager;
    public OutboxProviderBuilder WithTenantDetector<T>()  where T : class, IOutboxTenantDetector;
}
```

Пример (пакет провайдера, вызывается **до** `AddSaOutbox`, чтобы валидатор стартовал раньше расписаний):

```csharp
services.AddOutboxProvider(
    new OutboxProviderDescriptor(
        "PostgreSql",
        OutboxProviderCapabilities.PublishContext
        | OutboxProviderCapabilities.TenantDetection
        | OutboxProviderCapabilities.LockExtension
        | OutboxProviderCapabilities.Postponement),
    provider => provider
        .WithBulkWriter<OutboxBulkWriter>()
        .WithDeliveryManager<OutboxDeliveryManager>()
        .WithTenantDetector<OutboxTenantDetector>());
```

`WithDeliveryManager` опционален: провайдер только для публикации его не вызывает, и это корректно, пока в приложении нет consumer-групп.

### Реестр

```csharp
public interface IOutboxProviderRegistry
{
    OutboxProviderDescriptor Descriptor { get; }
}
```

Синглтон, регистрируется `AddOutboxProvider`. Может использоваться в health/диагностике приложения.

## Правила валидации

| Проверка | Когда | Результат |
|---|---|---|
| `Name` не пуст | `AddOutboxProvider` | `ArgumentException` |
| Зарегистрирован bulk-writer (`WithBulkWriter`) | `AddOutboxProvider` | `InvalidOperationException` |
| Второй провайдер с **другим** `Name` | `AddOutboxProvider` | `InvalidOperationException` |
| Повторный `AddOutboxProvider` с тем же `Name` | `AddOutboxProvider` | идемпотентно: маркер заменяется |
| Провайдер зарегистрирован под резолвимым ключом | построение `IOutboxProviderRegistry` | `InvalidOperationException` |
| `IOutboxBulkWriter` **зарегистрирован** | построение реестра | `InvalidOperationException` |
| `IOutboxDeliveryManager` **зарегистрирован** при наличии групп | построение реестра | `InvalidOperationException` |
| Capability `TenantDetection` ⇒ детектор **зарегистрирован** | построение реестра | `InvalidOperationException` |
| Каждая consumer-группа указывает на зарегистрированного провайдера (consistent `scopeKey`) | hosted-валидатор | `InvalidOperationException` с ключом группы и списком провайдеров |

Проверки построения реестра смотрят на **регистрации**, а не конструируют сервисы провайдера
(`IServiceProviderIsService`): построение storage-цепочки может открывать соединения и загружать
состояние, а реестр читается в том числе при сборке настроек delivery-job'ов.

Точки срабатывания:

1. `AddOutboxProvider` — статические проверки (имя, writer, дубликат).
2. `OutboxProviderValidationHostedService` — регистрируется и из `AddSaOutbox`, и из `AddOutboxProvider`
   (дедупликация по типу реализации). Сначала проверяет, что у каждой consumer-группы есть
   зарегистрированный провайдер, затем принудительно резолвит реестр каждого провайдера на старте
   хоста и один раз пишет провайдера в лог. Благодаря регистрации из `AddSaOutbox` группа без
   провайдера валит старт, даже если пакет провайдера не подключён вовсе.
3. Сборка настроек delivery-job'а — если реестр зарегистрирован, он резолвится и валидируется до первого тика. Это страхует случай, когда расписание зарегистрировано раньше валидатора.

## Следующие шаги

- **B (health/lifecycle):** реализовано — health-отчёт и warm-up провайдера; адаптер под `Microsoft.Extensions.Diagnostics.HealthChecks` остаётся маппингом на стороне приложения.
- **C (keyed):** реализовано — keyed storage-сервисы, `(providerKey, groupId)` для консьюмеров/менеджера,
  проверка согласованности `scopeKey` на старте.
- В версии 0.23 PostgreSQL принимает транзакцию через `PgOutboxPublishOptions.InTransaction`. Аренда по-прежнему определяется `OutboxRentToken`.

## Тесты

- регистрация: writer/descriptor/version, отсутствие writer'а, два разных провайдера, повторная регистрация;
- реестр: без провайдера, без delivery-manager'а при наличии групп, publish-only без групп, `TenantDetection` без детектора;
- hosted-валидатор: присутствует и стартует; группа под scope без провайдера валит старт и называет
  группу(ы) и scope; группы без единого провайдера тоже валят старт; два провайдера со своими
  группами проходят;
- PG/Redis: имена и capability-флаги дескрипторов;
- существующие тесты PG/Redis/ядра остаются зелёными.
