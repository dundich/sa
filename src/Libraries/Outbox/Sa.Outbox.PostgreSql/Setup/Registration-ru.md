# Отключение и повторная настройка провайдера

[← Пошаговая настройка](Readme-ru.md) · [English](Registration.md)

## Выключение провайдера

`WithEnabled(false)` — **регистрационный** выключатель, а не runtime-флаг:

```csharp
services.AddSaOutboxUsingPostgreSql(pg => pg
    .WithEnabled(configuration.GetValue("Outbox:PostgreSql:Enabled", true))
    .WithDataSource(...));
```

Колбэк конфигурации выполняется всегда, но в контейнер не попадает ничего: ни настройки, ни
keyed data source (поэтому `ValidateOnStart` не упадёт на отсутствующей строке подключения), ни
переопределения сериализатора/poison, ни consumer-группы, ни задачи `Sa.Schedule`. `Enabled` по
умолчанию `true`; выключенный провайдер не оставляет следа в DI, поэтому регистрацию можно держать в
коде для всех окружений и гасить конфигурацией. Провайдеры под другими ключами не затрагиваются. В
раздельной форме (`AddSaOutbox` + этот вызов) ядро всё равно регистрирует consumer-группы, поэтому
выключенный провайдер уронит стартовую проверку `scopeKey` с их именами в сообщении — не вызывайте
`AddSaOutbox` или используйте форму одного вызова.

## Повторная регистрация того же ключа

Повторная регистрация активного провайдера с тем же ключом вызывает `InvalidOperationException`.
Дополнительные настройки хранилища и опроса применяются по порядку до проверки параметров.
Подключение, сериализатор и обработчик ошибок задавайте при регистрации.

```csharp
services.AddSaOutboxUsingPostgreSql("orders", pg => pg
    .WithConnectionString(connectionString)
    .WithSchema("sales")
    .WithTablePrefix("events"));

services.ConfigureSaOutboxPostgreSql(
    configure: (_, settings) => settings.Partitions.Message.DropAfter(TimeSpan.FromDays(30)).RequireCompletedDeliveries(),
    configurePolling: (_, polling) => polling.WithPerTenantParallelism(2),
    scopeKey: "orders");
```

Data source, зарегистрированный под тем же ключом другим модулем, переиспользуется, а не
дублируется: «голый» `WithDataSource()` его заимствует. `WithDataSource(configure)` — это явное
намерение задать подключение, и оно применяется к этому ключу; если другой модуль его уже настроил,
`AddSaPostgreSqlDataSource` сообщит о дубликате, вместо того чтобы outbox молча оставил чужое
подключение.
