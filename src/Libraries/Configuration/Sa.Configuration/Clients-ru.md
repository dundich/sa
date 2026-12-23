# Настройки отдельных клиентов

[← Sa.Configuration](Readme-ru.md) · [English](Clients.md)

## Клиенты: ядро и оверлеи

Ядро хранит общие значения. У клиента **свой корень** с **теми же именами ключей**, положенный поверх общих: чтение сначала берёт значение клиента, а если его нет — значение ядра.

```text
ядро ("s3_url" = "A")                     ← общее значение
client1 ("s3_url" = "B1")                 ← отдельный корень, то же имя ключа
client2 ("s3_url" = "C")                  ← отдельный корень, то же имя ключа

cf["s3_url"]                             → "A"
clients.GetClient("client1")["s3_url"]   → "B1"
clients.GetClient("client2")["s3_url"]   → "C"
```

Префикса `sa:clients:{client}:{key}` нет: корни независимы, поэтому значения одного клиента не могут протечь ни в ядро, ни в другого клиента. Клиент существует с того момента, как провайдер вернул для него хотя бы одну строку.

Каноническая схема — две таблицы: общие значения в `setting`, переопределения в `client_settings` по `client_id`.

```sql
CREATE TABLE setting (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

INSERT INTO setting (key, value) VALUES
    ('s3_url',   'A'),
    ('theme',    'dark'),
    ('language', 'en');

CREATE TABLE client_settings (
    client_id TEXT NOT NULL,
    key       TEXT NOT NULL,
    value     TEXT NOT NULL,
    PRIMARY KEY (client_id, key)
);

INSERT INTO client_settings (client_id, key, value) VALUES
    ('client1', 's3_url', 'B1'),
    ('client1', 'theme',  'light'),
    ('client2', 's3_url', 'C'),
    ('client2', 'language', 'de');
```

Провайдер — это колбэк, который отдаёт плоские строки `(client_id, key, value)` сразу по всем клиентам; группировкой занимается реестр. Зависимости колбэка (до трёх плюс `CancellationToken`) приходят из DI:

```csharp
using Sa.Configuration.Clients;

builder.Services.AddSingleton<IClientSettingsStore, PgClientSettingsStore>();

builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    clients.Add<IClientSettingsStore>(
        (store, cancellationToken) => store.LoadAllAsync(cancellationToken));
});
```

Если клиенты лежат в статической конфигурации, база не нужна:

```json
{
  "s3_url": "A",
  "theme": "dark",

  "clients": {
    "acme": { "s3_url": "B1", "theme": "light" },
    "beta": { "s3_url": "C", "language": "de" }
  }
}
```

```csharp
builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
    clients.UseConfiguration(builder.Configuration));
```

Чтение:

```csharp
public sealed class SettingsEndpoints(IConfiguration core, IClientConfigurations clients)
{
    public string CoreS3Url => core["s3_url"]!;                              // "A"
    public string Client1S3Url => clients.GetClient("client1")["s3_url"]!;   // "B1"
    public string Client2S3Url => clients.GetClient("client2")["s3_url"]!;   // "C"
    public IReadOnlyCollection<string> Known => clients.Clients;             // ["client1", "client2"]
}
```

Неизвестный клиент видит только ядро; `TryGet` не бросает исключений даже при `ThrowForUnknownClient`. Провайдеры вызываются лениво и повторно при `ReloadDynamicAsync()`, поэтому новый клиент появляется без рестарта.

Правила наложения, keyed-инъекция (`[FromKeyedServices("acme")] IConfiguration`), подключение и удаление клиентов в рантайме — в разделе [Клиенты: полные правила](#клиенты-полные-правила).

## Клиенты: полные правила

**Провайдеры.** Колбэк `clients.Add<T1[,T2[,T3]]>(...)` получает от одного до трёх сервисов из контейнера плюс `CancellationToken` и возвращает строки `(client_id, key, value)` сразу по всем клиентам. Провайдер ничего не знает про корни, сплиттеры и префиксы.

| Форма | Когда использовать |
|---|---|
| `clients.Add<T1>((t1, ct) => rows)` | провайдеру нужен один сервис DI |
| `clients.Add<T1, T2>((t1, t2, ct) => rows)` | два сервиса (например, хранилище и логгер) |
| `clients.Add<T1, T2, T3>((t1, t2, t3, ct) => rows)` | три сервиса |
| `clients.UseConfiguration(configuration)` | клиенты и значения в секции конфигурации, база не нужна |
| `AttachAsync(client, source)` | клиент появляется в рантайме |
| `clients.Configure(o => …)` | настроить `ThrowForUnknownClient` / `EagerLoad` |

Провайдеров можно зарегистрировать несколько — строки объединяются по клиенту, при совпадении ключа побеждает пришедшая позже:

```csharp
builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
{
    clients.Add<IClientSettingsStore>((store, ct) => store.LoadAllAsync(ct));

    clients.Add<IDefaultsStore, ILogger<Clients>>(
        (defaults, logger, ct) => defaults.LoadAsync(logger, ct));
});
```

**Клиенты из секции.** `UseConfiguration` регистрирует такой же провайдер поверх секции: дочерние элементы — id клиентов, ключи внутри называются так же, как в ядре, и читаются **без** префикса секции. Другая раскладка — меняется только путь:

```csharp
clients.UseConfiguration(builder.Configuration, new ConfigurationClientSourceOptions
{
    SectionPath = "tenants",        // tenants:acme:s3_url, tenants:beta:s3_url, …
});
```

**Правила чтения.**

- значение клиента выигрывает у ядра по тому же ключу; если у клиента значения нет, берётся значение ядра;
- клиент видит только свой корень плюс ядро — никогда значения другого клиента; секция клиентов у секционного провайдера скрыта из каждого представления;
- пустая строка отбрасывается при чтении строк и делегирует значение ядра — `ClientConfigurationOptions.SkipEmptyValues` (по умолчанию включён); `false` делает пустую строку явным собственным значением; пустое значение, полученное трансформацией, остаётся локальным у клиента;
- неизвестный клиент читает значения ядра; `TryGet` сообщает, известен ли он, и не бросает исключений даже при `ThrowForUnknownClient` (бросает только `GetClient`);
- `Clients` — объединение id из провайдеров и клиентов, добавленных в рантайме;
- строки клиента проходят тот же проход, что и ядро: плейсхолдеры подставляются, алиасы раскрываются внутри собственных строк клиента (источник алиаса ищется сначала у клиента, потом в ядре). Производное значение, которое лишь повторяет ядро, в оверлей не копируется — клиент читает ядро «живьём»; нераскрытый плейсхолдер читается у клиента как пустая строка. Исключение — секционный провайдер: проход ядра обнуляет нераскрытый плейсхолдер до чтения секции, и клиент берёт значение ядра;
- ключи используют каноническую запись с `:`: `sa__pg__host` — та же настройка, что `sa:pg:host`.

Секции работают поверх обоих корней:

```csharp
IConfiguration db = clients.GetClient("client1").GetSection("db");
db["host"]; // значение client1, если оно есть, иначе значение ядра
```

**Алиасы и плейсхолдеры внутри оверлея** клиента работают как в ядре:

```text
ядро:    auth_base_url = https://core.example.com   → sa:scope:api:auth:base_url = https://core.example.com
client1: auth_base_url = https://acme.example.com   → sa:scope:api:auth:base_url = https://acme.example.com
client2: (такой строки нет)                         → https://core.example.com, читается «живьём» из ядра

client1: api_token = {{acme_token}}                 → подставленный секрет, никогда литерал
```

**Keyed-инъекция.** Когда id клиента известен на этапе компиляции, его корень достаётся по ключу:

```csharp
using Microsoft.Extensions.DependencyInjection;   // [FromKeyedServices]

public static class Clients
{
    public const string Acme = "acme";
    public const string Beta = "beta";
}

builder.Services.AddSaClientConfigurations(builder.Configuration, clients =>
    clients.UseConfiguration(builder.Configuration));

// Minimal API: известный клиент приходит из контейнера.
app.MapGet("/acme/settings", ([FromKeyedServices(Clients.Acme)] IConfiguration acme) => new
{
    S3Url = acme["s3_url"],        // "B1"
    Theme = acme["theme"],         // "light"
    Language = acme["language"],   // "en" — фолбэк на ядро
});

// Обычный сервис: та же keyed-инъекция в конструкторе.
public sealed class AcmeStorage([FromKeyedServices(Clients.Acme)] IConfiguration configuration)
{
    public string S3Url => configuration["s3_url"]!;
}

// Код, у которого есть IServiceProvider:
IConfiguration beta = app.Services.GetRequiredKeyedService<IConfiguration>(Clients.Beta);
beta["s3_url"];                    // "C"
```

Ключ — это id клиента из `client_settings.client_id` (или дочерний ключ секции), сравнение регистронезависимое. Инъекция выполняется при каждом разрешении, поэтому клиент, добавленный или обновлённый позже, виден на следующем запросе без перерегистрации. Keyed-регистрация использует `KeyedService.AnyKey`, так что работает и имя, известное только в рантайме. Перечисление keyed-сервисов не перечисляет клиентов — для этого есть `IClientConfigurations.Clients`.

Имя, известное только в рантайме, передаётся в реестр:

```csharp
app.MapGet("/settings/{client}", (string client, IClientConfigurations clients) =>
    new { Client = client, S3Url = clients.GetClient(client)["s3_url"] });
```

**Подключение и удаление в рантайме.**

```csharp
await clients.AttachAsync("acme", new MemoryConfigurationSource
{
    InitialData = new Dictionary<string, string?> { ["s3_url"] = "B1" },
});

await clients.RemoveAsync("acme");   // представление снова падает на значения ядра
```

`AttachAsync` заменяет существующий оверлей того же клиента и освобождает заменённый. `RemoveAsync` возвращает `false` и ничего не меняет для клиента, которого по-прежнему отдаёт провайдер: его оверлей всё равно был бы собран заново при следующем обращении. Удалить можно только вложение, добавленное в рантайме. Вложение используется как есть: цепочка трансформов выполняется для оверлеев из строк провайдеров, а не для подключённого `IConfigurationSource`.

Представления, возвращённые `GetClient`, «живые»: при каждом обращении они спрашивают у реестра текущий корень, поэтому attach/remove/reload виден через ссылку, полученную раньше. `GetReloadToken()` такого представления композитит ядро, оверлей и реестр, поэтому колбэк срабатывает и на attach/remove. Реестр потокобезопасен.
