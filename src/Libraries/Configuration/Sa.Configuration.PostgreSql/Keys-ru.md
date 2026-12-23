# Ключи и псевдонимы

[← Sa.Configuration.PostgreSql](Readme-ru.md) · [English](Keys.md)

## Ключи и разделители

Разделитель конфигурации — `:`, поэтому вложенная настройка читается как `configuration["sa:pg:host"]`.

По умолчанию источник хранит ключи **как есть** и ничего не переформатирует. Если база заполняется из тех же мест, что и переменные окружения (где разделитель — `__`), включите конвенцию окружения:

```csharp
var options = new PostgreSqlConfigurationOptions
    {
        SelectSql = "SELECT key, value FROM app_settings",
    DoubleUnderscoreAsSeparator = true,
};
```

```sql
INSERT INTO app_settings (key, value) VALUES
    ('sa__pg__host', 'db.internal'),   -- читается как sa:pg:host
    ('sa:pg:port',   '5432');          -- читается как sa:pg:port
```

Псевдоним работает в обе стороны: ключи хранятся в канонической форме с `:`, но `configuration["sa__pg__host"]` тоже вернёт значение. Одиночное подчёркивание — это данные, а не разделитель (`config_db` остаётся `config_db`). Замена идёт попарно, как в `AddEnvironmentVariables()`: `a____b` превращается в `a::b`.

После нормализации два ключа могут обозначать одну настройку. Если запрос вернул обе записи одного пути, это дубли, и правило `LastWins` решает, какое значение останется.

## Алиасы ключей

Сам этот пакет ключи не маппит. Явные алиасы — связка вида «C#-путь `sa:scope:api:auth:base_url` ← плоский `auth_base_url`» — живут в Secrets-слое **[Sa.Configuration](../Sa.Configuration)** и применяются к суммарной конфигурации **всех** провайдеров:

```csharp
using Sa.Configuration;

builder.Configuration.AddSaConfiguration(new SecretOptions
{
    KeyAliases = new KeyAliasOptions
    {
        KeyAliases =
        {
            ["sa:scope:api:auth:base_url"] = "auth_base_url",
            ["sa:scope:api:auth:token_ttl"] = "auth_token_ttl",
        },
    },
});
```

Если этот PostgreSQL-источник зарегистрирован **после** прохода алиасов и сам хранит канонические пути, финализируйте конвейер — тогда алиасы лягут поверх него:

```csharp
builder.Configuration
    .AddSaPostgreSqlConfiguration(...)
    .AddSaConfiguration(...)
    .FinalizeSaConfiguration();
```

Полное поведение алиасов — в [Sa.Configuration](../Sa.Configuration/Keys-ru.md#алиасы-полные-правила).
