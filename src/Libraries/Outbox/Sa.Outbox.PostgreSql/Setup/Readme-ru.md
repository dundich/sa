# Пошаговая настройка

[English](Readme.md)

[← Sa.Outbox.PostgreSql](../Readme-ru.md)

Пошаговая настройка PostgreSQL-провайдера: тенанты, регистрация консьюмеров, подключение, сериализация, обработка «ядовитых» сообщений, настройки таблиц и ручной запуск задач. Часть документации [`Sa.Outbox.PostgreSql`](../Readme-ru.md); справочник настроек — в [`Configuration/Readme-ru.md`](../Configuration/Readme-ru.md).

Укажите один и тот же tenant при публикации и доставке. Каждая группа ведёт собственную позицию чтения и обрабатывает сообщения независимо.

## Подключение к PostgreSQL

Внутри `AddSaOutboxUsingPostgreSql`:

```csharp
.AddSaOutboxUsingPostgreSql(cfg => cfg
    .WithDataSource(ds => ds
        .Options(ob => ob.Configure(o => o.ConnectionString =
            "Host=...;Database=...;Username=...;Password=...")
        // Пулинг, таймауты и search path задаются внутри самой строки подключения, например:
        // "Host=...;Minimum Pool Size=5;Maximum Pool Size=100;Search Path=outbox"
    ))
    // ...
)
```

## Настройка тенантов

Внутри `AddSaOutbox`:

```csharp
.AddSaOutbox(builder => builder
    .WithTenants((_, ts) => ts
        .WithTenantIds(1, 2, 3)                         // Фиксированный список
        // .WithAutoDetect()                             // Автоопределение из сообщений
        // .WithTenantSource(myTenantSource)             // Свой ITenantSource
        // .WithTenantProvider(ct => ...)                // Func<CancellationToken, ValueTask<int[]>>
    )
    // ...
)
```

Детектор для `WithAutoDetect()` поставляет пакет-провайдер; чтобы заменить его, зарегистрируйте свой
на уровне провайдера (`AddOutboxProvider(..., p => p.WithTenantDetector<MyDetector>())`). Параллелизм
по тенантам — настройка консьюмер-группы: `WithPerTenantMaxDegreeOfParallelism(4)` у её
`OutboxConsumerSettingsBuilder` (см. ниже).

## Регистрация консьюмеров

Внутри `AddSaOutbox`:

```csharp
.AddSaOutbox(builder => builder
    .WithDeliveries(b => b
        // Простейший вариант — имя consumer group из типа
        .AddDeliveryScoped<GreetingConsumer, EmailSent>()

        // Кастомное имя группы (несколько консьюмеров на один тип)
        .AddDeliveryScoped<EmailAnalyticsConsumer, EmailSent>("analytics")

        // С настройками
        .AddDeliveryScoped<OrderConsumer, OrderCreated>((_, settings) =>
        {
            settings
                .WithInterval(TimeSpan.FromSeconds(5))
                .StartImmediately()                     // стартовать сразу
                .WithMaxBatchSize(16)                   // макс сообщений в батче
                .WithMaxDeliveryAttempts(3)             // стоп ретраев после N попыток
                .WithLockDuration(TimeSpan.FromSeconds(10))
                .WithLookbackInterval(TimeSpan.FromDays(7));
        })
    )
    // ...
)
```

## Оглавление

- [Настройка групп и частоты опроса](Groups-ru.md)
- [Сериализация и проблемные сообщения](Payloads-ru.md)
- [Имена таблиц и запуск миграций](Database-ru.md)
- [Отключение и повторная настройка провайдера](Registration-ru.md)
