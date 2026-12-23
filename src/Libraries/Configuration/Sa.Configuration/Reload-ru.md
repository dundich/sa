# Обновление настроек во время работы

[← Sa.Configuration](Readme-ru.md) · [English](Reload.md)

## Обновление динамического слоя

`IConfigurationRoot.Reload()` перечитывает **все** провайдеры, включая файлы. Когда нужно обновить только слой БД, используйте runtime:

```csharp
ISaConfigurationReloader reloader = app.Services.GetRequiredService<ISaConfigurationReloader>();

await reloader.ReloadDynamicAsync(cancellationToken);
```

Перезагружаются динамические провайдеры, затем проход (плейсхолдеры, алиасы, свои трансформы) пересчитывается от свежих значений, затем поднимаются reload-токены. Статические провайдеры и их file watcher'ы не трогаются. Неудачная загрузка оставляет предыдущий снимок: временная проблема с БД не обнулит работающую конфигурацию.

Фоновая служба не регистрируется, пока её не попросят:

```csharp
builder.Services.AddSaConfigurationRuntime(builder.Configuration);   // только вручную
builder.Services.AddSaConfigurationRuntime(builder.Configuration, o =>
{
    o.InitialLoad = SaDynamicInitialLoad.Hosted;      // загрузка до старта сервера
    o.DynamicReload = true;                           // периодический опрос
    o.DynamicReloadInterval = TimeSpan.FromSeconds(15);
});
```

Все опции и поведение при позднем связывании (`FromServices`) — в разделе [Обновление динамики: опции](#обновление-динамики-опции).

## Обновление динамики: опции

| Опция | По умолчанию | Смысл |
|-------|--------------|-------|
| `InitialLoad` | `Explicit` | `Explicit` — ничего не происходит, пока вы не вызовете `EnsureInitializedAsync`; `Hosted` — однократный хук грузит до первого запроса, ошибка валит старт; `Background` — хост стартует сразу, ошибка логируется |
| `DynamicReload` | `false` | регистрирует ровно одну hosted-службу с `PeriodicTimer`; без неё таймера нет |
| `DynamicReloadInterval` | 30 с | период опроса |
| `DynamicReloadInitialDelay` | `null` | задержка перед первым опросом (по умолчанию — один интервал) |

Позднее связывание (`PgConfigurationConnection.FromServices()`) резолвится из контейнера во время `EnsureInitializedAsync`, то есть после `builder.Build()`; при явных `DataSource`/`ConnectionString` шаг инициализации не нужен. Инициализация идемпотентна; неудачный периодический reload просто логируется, а предыдущий снимок остаётся в силе.
