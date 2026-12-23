# Состояние, очередь и инициализация

[← PlugServices: точка подключения провайдера](Readme-ru.md) · [English](Health.md)

## Health на провайдера (срез 3, часть 1)

Ядро не тащит `Microsoft.Extensions.Diagnostics.HealthChecks`: контракт нейтрален, маппинг — одна
строка на стороне приложения.

```csharp
public sealed record OutboxProviderHealthReport(
    string ProviderKey, bool Healthy, string? Reason = null, TimeSpan Latency = default);

public interface IOutboxProviderHealth
{
    ValueTask<OutboxProviderHealthReport> CheckAsync(CancellationToken cancellationToken = default);
}

public interface IOutboxHealth
{
    ValueTask<IReadOnlyList<OutboxProviderHealthReport>> CheckAsync(CancellationToken cancellationToken = default);
}
```

- `IOutboxProviderHealth` регистрируется провайдером **keyed**; PG выполняет `SELECT 1` на своём
  data source, Redis — `PING`. Провайдер без проверки считается здоровым (`Reason = null`), чтобы
  добавление провайдера не делало readiness красным.
- `IOutboxHealth` (unkeyed singleton) обходит **все** зарегистрированные provider key, штампует
  `ProviderKey`, измеряет задержку, и превращает исключение проверки в `Healthy = false` с текстом
  ошибки — одна сломанная проверка не роняет агрегат.
- Пример эндпоинта:

```csharp
app.MapGet("/health/outbox", async (IOutboxHealth health, CancellationToken ct) =>
{
    IReadOnlyList<OutboxProviderHealthReport> reports = await health.CheckAsync(ct);
    return reports.All(r => r.Healthy)
        ? Results.Ok(reports)
        : Results.Problem(string.Join("; ", reports.Where(r => !r.Healthy).Select(r => $"{r.ProviderKey}: {r.Reason}")));
});
```

## Проба backlog

`IOutboxBacklogProbe` — опциональный keyed-хук, который питает gauge'и `outbox.backlog.messages` и
`outbox.delivery.age` (см. [раздел метрик](../Monitoring-ru.md#метрики)):

```csharp
public sealed record OutboxBacklogTarget(
    string ConsumerGroup, TimeSpan LookbackInterval, TimeSpan BatchingWindow);

public sealed record OutboxBacklogEntry(string ConsumerGroup, long ReadyCount, TimeSpan OldestAge);

public interface IOutboxBacklogProbe
{
    ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
        IReadOnlyCollection<OutboxBacklogTarget> targets,
        CancellationToken cancellationToken = default);
}
```

- Регистрируется **keyed** по ключу провайдера, рядом с `IOutboxProviderHealth`. Провайдер без неё не
  публикует серии вообще, поэтому «этот провайдер не умеет» никогда не выглядит как пустая очередь.
- Ядро вызывает её из цикла обновления метрик — не чаще раза в 30 секунд и никогда из пути
  доставки — переиспользует ответ для всех скрейпов между обновлениями и сохраняет последний удачный
  сэмпл, если проба бросает исключение (одно предупреждение на инцидент, дальше debug).
- **Одна запись на каждую запрошенную группу, включая группы с нулём.** Пустой результат зарезервирован
  за «нечего сообщать» и не должен означать «пустая очередь»: разница — в отсутствующей серии.
- Предикаты обязаны повторять запрос аренды — поэтому `LookbackInterval` и `BatchingWindow` группы
  едут в target, — иначе gauge показывает работу, которую цикл доставки никогда не арендует.
- PostgreSQL реализует её одним запросом `SqlTrackBacklog` на группу, агрегируя всех тенантов
  провайдера: пять арендуемых статусов и двустороннее окно из `SqlLockAndSelect`, без предикатов по
  part/payload type (группа привязана к одному типу сообщения).

## Warm-up провайдера (init/lifecycle)

Провайдерские сервисы ленивые, поэтому «хост стартовал» не значит «хранилище готово».
`IOutboxProviderInitializer` — опциональный keyed-хук, который выполняется **до первого цикла
доставки**:

```csharp
public interface IOutboxProviderInitializer
{
    ValueTask InitializeAsync();
}
```

- Core держит `OutboxProviderInitialization`: один `Task` на provider key, общий для всех групп
  провайдера; после успеха — мгновенный no-op, после ошибки — запись сбрасывается, и следующий тик
  повторяет прогрев.
- `DeliveryJob` ждёт гейт перед `ProcessMessages`; ошибка прогрева уходит в обычную политику ошибок
  job'а (`ThenCloseApplication`), а не всплывает на случайном тике.
- Ожидание наблюдает `CancellationToken` вызывающего (shutdown не ждёт коннект); сам хук токена не
  принимает, потому что прогрев общий для всех групп провайдера и не должен отменяться отменой
  одного вызывающего. Ограничивают его таймауты команд провайдера.
- Порядок регистрации провайдера и ядра не важен — гейт ленивый, а не hosted-service.
- Реализации: PG — `SELECT 1` на своём data source; Redis — `PING`. Провайдер без инициализатора
  валиден (первая команда и так открывает соединение).

## Выключение провайдера

У обоих конфигураторов провайдеров есть `WithEnabled(bool enabled = true)`. Значение вычисляется в
момент применения регистрации, а не на каждом цикле доставки, — это **переключатель развёртывания**,
а не runtime-флаг:

```csharp
services.AddSaOutboxUsingPostgreSql(pg => pg
    .WithEnabled(configuration.GetValue("Outbox:PostgreSql:Enabled", true))
    .WithDataSource(...));
```

Выключенный провайдер не применяет ничего: ни настройки, ни keyed data source / соединение Redis
(поэтому отсутствующий сервер не может уронить стартовую валидацию), ни переопределения
сериализатора/poison — а `Setup` выходит до регистрации ядра, consumer-групп и задач `Sa.Schedule`
этого скоупа. Ключ выключенного провайдера не попадает в `IOutboxProviderRegistry`, поэтому
стартовая проверка согласованности `scopeKey` тоже молчит. Остальные провайдеры работают как
обычно; `Enabled` по умолчанию `true`.

В раздельной форме регистрации (`AddSaOutbox` + `AddSaOutboxUsing...`) ядро всё равно регистрирует
consumer-группы этого скоупа, поэтому выключенный провайдер уронит стартовую проверку `scopeKey` с их
именами в сообщении. Не вызывайте `AddSaOutbox` для этого скоупа или используйте форму одного
вызова — `Setup` в ней выходит до регистрации ядра.
