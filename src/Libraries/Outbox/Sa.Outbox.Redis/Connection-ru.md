# Подключение Redis и несколько провайдеров

[← Sa.Outbox.Redis](Readme-ru.md) · [English](Connection.md)

## Подключение

Соединение резолвится лениво, при первой команде, в порядке приоритета:

1. `WithDatabase(IDatabase)` / `WithDatabase(Func<IServiceProvider, IDatabase>)`
2. `WithConnectionMultiplexer(IConnectionMultiplexer)` или его фабрика
3. `IDatabase`, который приложение зарегистрировало в контейнере (до `AddSaOutboxUsingRedis`);
   собственный unkeyed-алиас default-провайдера не считается — keyed-провайдер его не занимает
4. `IConnectionMultiplexer`, уже зарегистрированный в контейнере
5. строка подключения: `WithConnectionString("…")` или `ConnectionStrings:Redis`

Мультиплексор создаёт и диспозит **только** путь со строкой подключения. Переданный приложением
(или зарегистрированный в DI) мультиплексор/база принадлежит вызывающему и никогда не диспозится
Outbox-ом — его можно делить с кэшем, SignalR и т.п.

## Выключение провайдера

`WithEnabled(false)` — **регистрационный** выключатель, а не runtime-флаг:

```csharp
services.AddSaOutboxUsingRedis(cfg => cfg
    .WithEnabled(configuration.GetValue("Outbox:Redis:Enabled", true))
    .WithConnectionString("localhost:6379"));
```

Колбэк конфигурации выполняется всегда, но в контейнер не попадает ничего: ни настройки, ни
соединение (мультиплексор, база или фабрика), ни переопределения сериализатора/poison, ни
consumer-группы, ни задачи `Sa.Schedule`. `Enabled` по умолчанию `true`; выключенный провайдер не
оставляет следа в DI, поэтому регистрацию можно держать в коде для всех окружений и гасить
конфигурацией. Провайдеры под другими ключами не затрагиваются. В раздельной форме (`AddSaOutbox` +
этот вызов) ядро всё равно регистрирует consumer-группы, поэтому выключенный провайдер уронит
стартовую проверку `scopeKey` с их именами в сообщении — не вызывайте `AddSaOutbox` или используйте
форму одного вызова.

## Повторная регистрация того же ключа

Повторный `AddSaOutboxUsingRedis(..., scopeKey)` для одного ключа допустим: контракты провайдера,
стартовый валидатор, layout guard, регистрации consumer-групп и расписание дедуплицируются.
Колбэки настроек outbox из последней регистрации заменяют ранее записанные, поэтому выполняются
один раз — а не по разу на регистрацию. Подключение принадлежит **первой** регистрации, поэтому
соединение настраивайте один раз.

## Настройки

Слои настроек, ключи, обрезка и «ядовитые» сообщения — в отдельном документе:
[Configuration/Readme-ru.md](Configuration/Readme-ru.md).

## Несколько провайдеров в контейнере

`AddSaOutboxUsingRedis` принимает провайдерский ключ (он же `scopeKey`), поэтому в одном
контейнере можно держать несколько Redis-outbox'ов — со своим подключением, настройками, расписанием
и consumer-группами:

```csharp
services
    .AddSaOutboxUsingRedis(
        "cache",                                     // provider key
        r => r.WithConnectionString("cache"),
        outbox => outbox.WithDeliveries(d => d.AddBatchConsumerSingleton<CacheConsumer, CacheEvent>("cache_events")))
    .AddSaOutboxUsingRedis(
        "billing",
        r => r.WithConnectionString("billing"),
        outbox => outbox.WithDeliveries(d => d.AddBatchConsumerSingleton<InvoiceConsumer, Invoice>("invoices")));

var cache = sp.GetRequiredService<IOutboxPublisherResolver>().GetPublisher("cache");
```

- Настройки, named options, `IDatabase` и все команды — per provider; `WithOutboxSettings` /
  `WithConfiguration` применяются только к своему ключу. `WithMessageSerializer` тоже keyed: влияет
  только на этот провайдер, а провайдер без своего сериализатора следует общему уровня контейнера
  (последний fallback — core JSON).
- Если провайдер на не-дефолтном ключе не задал свой префикс, ключи автоматически получают суффикс
  `:{providerKey}` (`sa:outbox:cache:...`) — два провайдера на одной Redis БД не пересекаются.
- Без ключа (`AddSaOutboxUsingRedis(cfg)`) всё работает как раньше: default key `outbox`, префикс
  `sa:outbox`, unkeyed-алиасы `IDatabase`/настроек/паблишера.
- Стартовая проверка `RedisMultiProviderGuard` падает, если два провайдера смотрят в один endpoint
  и базу с одинаковым префиксом (иначе каждое сообщение доставлялось бы дважды); явная фабрика
  `IDatabase`/`IConnectionMultiplexer` не проверяется — её endpoint неизвестен до запуска.
- Тенанты — per provider (`TenantSettings` keyed; настройки дефолтного провайдера служат общим
  fallback), а id consumer-групп могут совпадать (композитные ключи).
