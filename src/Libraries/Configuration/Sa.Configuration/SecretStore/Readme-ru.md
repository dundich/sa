# Secrets — Управление секретами

[English](Readme.md)

Класс `Secrets` даёт единый способ хранить и получать чувствительные данные — API-ключи, пароли к базам, прочие настройки — из разных источников. Он создан для безопасного доступа к секретам в приложении и позволяет подставлять значения в плейсхолдеры строк.

## Порядок загрузки конфигурации

Цепочка по умолчанию (`Secrets.CreateDefault()`) разрешается с приоритетом LIFO — побеждает последнее хранилище:

| # | Источник | Роль |
|---|----------|------|
| 1 | `secrets.txt` | открытые значения по умолчанию |
| 2 | `secrets.{env}.txt` | открытые значения для окружения |
| 3 | `secrets.pub` | зашифрованные значения по умолчанию |
| 4 | `secrets.{env}.pub` | зашифрованные значения для окружения |
| 5 | `secrets.{client}.pub` | зашифрованные значения для клиента |
| 6 | `secrets.{client}.{env}.pub` | зашифрованные значения для клиента и окружения |
| 7 | `.env` | локальные переопределения; там же лежит ключ расшифровки |
| 8 | `.env.{env}` | локальные переопределения для окружения |
| 9 | Переменные окружения | перекрывают любой файл |
| 10 | Аргументы командной строки | наивысший приоритет |

`{env}` — это точное значение `Secrets.GetEnvironmentName()` (`DOTNET_ENVIRONMENT` → `ASPNETCORE_ENVIRONMENT` → `environment`, иначе `Production`). Для коротких имён вроде `dev` задайте `DOTNET_ENVIRONMENT=dev` — имена и открытых, и зашифрованных файлов следуют за ним.

Пути к файлам ищутся сначала относительно текущей рабочей директории, затем в `AppContext.BaseDirectory`.

### Пример

secrets.txt
```
# Postgres

sa_pg_user=user
sa_pg_password=password
sa_pg_host=localhost
sa_pg_port=5432
sa_pg_database=postgres
sa_pg_schema=public

# ElasticSearch
sa_es_connection=http://login:password@localhost:9202
```

appsettings.json
```
{
    "pg": {
      "connection": "User ID={{sa_pg_user}};Password={{sa_pg_password}};Host={{sa_pg_host}};Port={{sa_pg_port}};Database={{sa_pg_database}};Pooling=true;SearchPath={{sa_pg_schema}};Command Timeout=180;"
    },
    "es": {
      "connection": "{{sa_es_connection}}"
    }
}
```

## Динамическое разрешение

Сначала проверяются хранилища. Если ключа нет ни в одном, `Resolver` получает последний шанс — сюда можно подключить Vault, HTTP-вызов или кэш:

```csharp
SecretOptions options = new()
{
    Resolution = new SecretResolutionOptions
    {
        Resolver = key => vault.TryGet(key, out string? value) ? value : null,
        OnUnresolvedSecret = miss => logger.LogWarning(
            "Секрет {Key} не разрешён (необязательный: {Optional})", miss.Key, miss.IsOptional),
    },
};
```

Порядок разрешения одного плейсхолдера:

1. цепочка хранилищ (LIFO — побеждает последнее);
2. `Resolution.Resolver`;
3. если резолвер вернул `null`, маркер `?` в `{{?key}}` (или `returnNullIfSecretNotFound: true`) решает между `null` и исключением.

`OnUnresolvedSecret` срабатывает только при подстановке плейсхолдеров, после промаха резолвера и до решения `null`/исключение; он получает ключ и признак необязательности, но не значение секрета.

> Конфигурационный пайплайн вызывает `PopulateSecrets(..., returnNullIfSecretNotFound: true)`, поэтому неразрешённый плейсхолдер конфигурации становится `null` и всё равно попадает в `OnUnresolvedSecret`. Прямые вызовы строгие, если только плейсхолдер не `{{?key}}` и не передан флаг.

## Оглавление

- [Чтение и проверка зашифрованных файлов](EncryptedFiles-ru.md)
