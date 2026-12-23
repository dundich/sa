# Схема таблицы, параметры и порядок загрузки

[← Sa.Configuration.PostgreSql](Readme-ru.md) · [English](Reference.md)

## Подробности

### Опции

| Опция | По умолчанию | Значение |
|-------|--------------|----------|
| `MaxAttempts` | `3` | Общее число попыток загрузки, включая первую. `0` и `1` означают одну попытку |
| `MedianFirstRetryDelay` | `530` | Медианная задержка первого повтора в мс; каждая задержка джиттерится. Первый повтор всегда мгновенный |
| `SkipEmptyValues` | `true` | Отбрасывать строки, у которых **значение** `NULL` или пустое. Подробнее — в разделе *Слои*. Пустые **ключи** отбрасываются независимо от этой настройки |
| `DoubleUnderscoreAsSeparator` | `false` | При `true` читать `__` в ключе как разделитель `:`, то есть `sa__pg__host` ≡ `sa:pg:host` |
| `LastWins` | `true` | При дублях ключей побеждает последняя строка. `false` — первая |

```csharp
builder.Configuration.AddSaPostgreSqlConfiguration(
    PgConfigurationConnection.ConnectionString("..."),
    new PostgreSqlConfigurationOptions
    {
        SelectSql = "SELECT key, value FROM app_settings",
        MaxAttempts = 5,
        MedianFirstRetryDelay = 200,
        SkipEmptyValues = false,
        DoubleUnderscoreAsSeparator = true,
        LastWins = true,
    });
```

При временных ошибках Npgsql (сетевые сбои, SQLSTATE `08xxx`) запрос повторяется по схеме decorrelated jitter back-off. Пул соединений создаётся один раз и переиспользуется всеми вызовами `Reload()`, а не заново на каждую загрузку.

`ToString()` переопределён и у options, и у стратегии подключения: значения параметров только считаются, но не выводятся, а пароль в строке подключения маскируется. Поэтому и то и другое безопасно интерполировать в логи.

### Поведение при загрузке

| Сценарий | Результат |
|----------|-----------|
| Ключ `NULL` | Пропускается — всегда, независимо от `SkipEmptyValues` |
| Ключ пустой или состоит только из пробелов | Пропускается — всегда, независимо от `SkipEmptyValues` |
| Значение `NULL` в БД | По умолчанию пропускается — см. *Слои* |
| Значение — пустая строка или только пробелы | По умолчанию пропускается — см. *Слои* |
| Пробелы по краям ключа или значения | Обрезаются |
| Ключ содержит `__` | Читается как разделитель `:` только при `DoubleUnderscoreAsSeparator = true` |
| Запрос вернул меньше 2 колонок | `InvalidOperationException` с фактическим числом колонок |
| Временная ошибка подключения | Повторяется до `MaxAttempts` |
| Постоянная ошибка запроса | Падает на первой попытке |
| Ошибка после всех повторов | `InvalidOperationException` с оригинальным исключением в `InnerException` |
| Отмена загрузки | `OperationCanceledException` — никогда не оборачивается |
| Дубли ключей в результате | Побеждает последняя строка (`LastWins`) |

### Слои

`IConfiguration` берёт значение из источника с наивысшим приоритетом, который содержит этот ключ. При `SkipEmptyValues = true` (по умолчанию) значение `NULL` или пустая строка в БД означают, что источник просто не содержит этого ключа, и за него отвечает источник с меньшим приоритетом:

```csharp
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["feature_x"] = "fallback"
});
// в БД feature_x = ''  →  configuration["feature_x"] == "fallback"
```

Установите `SkipEmptyValues = false`, чтобы сохранять эти значения и перекрывать всё, что ниже:

```csharp
// в БД feature_x = ''  →  configuration["feature_x"] == ""
```

Значение `NULL` не может перекрыть источник с меньшим приоритетом, потому что `ConfigurationRoot` продолжает обход провайдеров, пока они возвращают `null`. Перекрывает только пустая строка.

### Схема таблицы

Минимальная таблица, необходимая для провайдера:

```sql
CREATE TABLE app_settings (
    key   VARCHAR PRIMARY KEY,
    value TEXT
);

-- Пример данных
INSERT INTO app_settings (key, value) VALUES
    ('theme',      'dark'),
    ('language',   'en'),
    ('debug_mode', '');   -- по умолчанию пропускается: делегируется источникам ниже
```

`PRIMARY KEY` на `key` не обязателен — без него дубли разрешаются по правилу `LastWins`.

### Зависимости

- `Microsoft.Extensions.Configuration`
- `Npgsql` (`NpgsqlParameter` входит в публичный API)
- `Sa.Data.PostgreSql` (обёртка Npgsql с `PgRetryStrategy` и `IPgDataSource`)
- `Sa.Configuration` (маркер динамического источника, runtime/reloader и реестр клиентских конфигураций)
