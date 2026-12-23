# Регистрация обработчика и appsettings

[← Sa.Utils.WorkQueue](Readme-ru.md) · [English](Registration.md)

## Быстрый старт

### 1️⃣ Реализуйте процессор

```csharp
public sealed class OrderWork(ILogger<OrderWork> logger) : ISaWork<OrderInput>
{
    public async Task Execute(OrderInput input, CancellationToken ct)
    {
        logger.LogInformation("Processing order {OrderId}", input.OrderId);
        await ProcessOrderAsync(input, ct); // Ваша бизнес-логика
    }
}
```

### 2️⃣ Зарегистрируйте в DI

```csharp
builder.Services.AddSaWorkQueue<OrderInput>(
    configure: b => b
        .UseProcessor<OrderWork>()
        .WithReaderCancellationOrder(SaReaderCancellationOrder.RoundRobin)
        .WithStatusCallback((input, result) =>
        {
            // logger.LogDebug("Заказ {Id} → {Status}", input.OrderId, result.Status);
        })
        .FromConfiguration("WorkQueue"));
```

Сериализуемая половина (ёмкость, параллелизм, стратегии, таймауты) может жить в
`appsettings` — см. [Конфигурация из appsettings](#конфигурация-из-appsettings-microsoftextensionsoptions).
Если колбэку нужны сервисы из контейнера — используйте escape hatch `Configure` builder'а:

```csharp
b.Configure((sp, opts) =>
{
    var log = sp.GetRequiredService<ILogger<OrderWork>>();
    return opts.WithStatusCallback((input, result) =>
        log.LogInformation("Заказ {Id} → {Status}", input.OrderId, result.Status));
})
```

### 3️⃣ Используйте через внедрение

```csharp
public class OrderService(ISaWorkChannel<OrderInput> queue)
{
    // false только в режиме Skip, когда буфер полон и элемент отброшен
    public async Task<bool> SubmitAsync(OrderInput order, CancellationToken ct)
        => await queue.EnqueueAsync(order, ct);

    public async Task WaitForCompletionAsync(CancellationToken ct)
        => await queue.WaitForIdleAsync(cancellationToken: ct);

    public bool IsIdle() => queue.IsIdle();
    public int Pending => queue.QueueTasks;
}
```

## Настройка `SaWorkQueueOptions<TInput>`

Все параметры — immutable record поля с fluent-методами `With*`:

```csharp
SaWorkQueueOptions<TInput>.Create(processor)
    .WithConcurrencyLimit(int)                    // Параллельных читателей (по умолч.: кол-во ядер)
    .WithQueueCapacity(int)                       // Ёмкость канала (по умолч.: равно MaxConcurrency)
    .WithMaxConcurrency(int)                      // Абсолютный потолок читателей (по умолч.: кол-во ядер)
    .WithSingleWriter(bool)                       // Оптимизация для сценариев с одним писателем
    .WithReaderCancellationOrder(enum)             // Lifo | Fifo | RoundRobin | Random
    .WithReaderCancelMode(enum)                   // Hard | Soft — in-flight работа при удалении читателя
    .WithEnqueueStrategy(enum)                    // Wait | Skip | Throw — поведение при полном буфере
    .WithMaxPendingWriters(1024)
    .WithProducerCancellation(enum)               // Observe | Detached — хранить токен продюсера после принятия или нет
    .WithStatusCallback(Action<TInput, SaWorkResult>)
    .WithHandleItemFaulted(Func<TInput, Exception, SaExecutionErrorStrategy>)
    .WithItemDisplayName(Func<TInput, string>)    // Пользовательское имя элемента для логирования
    .WithShutdownTimeout(TimeSpan)                 // Макс. ожидание читателей при shutdown/dispose (по умолч.: 30с)
    .WithTimeProvider(TimeProvider)                // Часы для всех ограниченных ожиданий (по умолч.: System; только для тестов)
```

`WithTimeProvider` существует, чтобы `ShutdownTimeout` можно было проверить, не пережидая
его в реальном времени: все ожидания в очереди измеряются по этим часам, поэтому подставив
управляемые часы, 30-секундный таймаут истекает мгновенно. Часы управляют только ожиданиями,
не процессорами, поэтому «прыгающие» часы не могут испортить состояние очереди. В
продакшен-коде не трогайте этот параметр.

### Создание опций

```csharp
// Через реализацию ISaWork<TInput>
var opts = SaWorkQueueOptions<OrderInput>.Create(new OrderWork(logger));

// Через делегат (без класса)
var opts = SaWorkQueueOptions<OrderInput>.Create(async (input, ct) => {
    await ProcessAsync(input, ct);
});
```

## Конфигурация из appsettings (Microsoft.Extensions.Options)

Сериализуемая половина очереди живёт в `SaWorkQueueSettings` и проходит через стандартный
конвейер опций — привяжите секцию через `.FromConfiguration(...)`:

```json
{
  "WorkQueue": {
    "ConcurrencyLimit": 4,
    "QueueCapacity": 100,
    "MaxConcurrency": 16,
    "SingleWriter": false,
    "EnqueueStrategy": "Wait",
    "ProducerCancellation": "Detached",
    "MaxPendingWriters": 1024,
    "ReaderCancelMode": "Hard",
    "ReaderCancellationOrder": "RoundRobin",
    "ShutdownTimeout": "00:00:30"
  }
}
```

```csharp
builder.Services.AddSaWorkQueue<OrderInput>(
    b => b
        .UseProcessor<OrderWork>()
        .FromConfiguration("WorkQueue"));
```

Тот же делегат владеет и конвейером настроек — `.Options(...)` отдаёт стандартный
`OptionsBuilder<SaWorkQueueSettings>`, так что для всего один канал конфигурации:

```csharp
builder.Services.AddSaWorkQueue<OrderInput>(
    b => b
        .UseProcessor<OrderWork>()
        .WithQueueCapacity(64)                      // кодовый дефолт — его перебивает конфиг
        .FromConfiguration("WorkQueue")             // привязка секции — важнее кода
        .Options(o => o                             // escape hatch — перебивает конфиг
            .Configure(x => x.ConcurrencyLimit = 4)
            .Validate(x => x.QueueCapacity > 0, "QueueCapacity must be positive")));
```

Что стоит знать:

- **Один именованный экземпляр опций на тип элемента** (`typeof(TInput).FullName`), поэтому
  очереди разных типов в одном контейнере привязываются к разным секциям и не видят значений
  друг друга.
- **Приоритет.** Конвейер идёт в порядке: кодовые дефолты `With*` из builder'а →
  `BindConfiguration` → действия `Options(...)` builder'а → валидация. Биндер перезаписывает
  только присутствующие в секции ключи, поэтому **конфигурация побеждает код**, а всё, о чём
  секция молчит, остаётся кодовым значением; `Configure` внутри `Options(...)` (и queue-level
  `Configure` builder'а, выполняющийся на resolve) перебивает конфигурацию.
- **Валидация.** `SaWorkQueueSettingsValidator` (`IValidateOptions`, AOT-совместим) проверяет
  те же правила, что и конструктор очереди, — `QueueCapacity` ≥ 1, `ConcurrencyLimit` ≥ 0,
  `MaxConcurrency` ≥ 0, положительный `ShutdownTimeout`, — а `ValidateOnStart()` превращает
  неверную секцию в `OptionsValidationException` при старте хоста, а не посреди работы.
- **Снапшот.** Настройки читаются один раз — при создании очереди; перезагрузка конфигурации
  не трогает работающую очередь. `ConcurrencyLimit` и так остаётся изменяемым на лету через
  свойство очереди.
