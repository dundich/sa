# Корневые папки и несколько экземпляров

[← Sa.Data.TempFolder](Readme-ru.md) · [English](Registration.md)

## Из конфигурации

```json
{
  "TempFolder": {
    "RootPath": "/var/tmp/uploads",
    "MaxAge": "06:00:00",
    "FolderPrefix": "up_",
    "CleanupInterval": "01:00:00",
    "TrackVolume": true,
    "MaxTotalSize": 10737418240
  }
}
```

```csharp
builder.Services.AddSaTempFolder("uploads", b => b.FromConfiguration("TempFolder"));
```

Скалярные значения биндятся из секции; `OnVolumeExceeded` и `OnFreeSpaceReached` — код-каналы, конфигурация их никогда не создаёт. Секция биндится первым шагом — после канала `Defaults(...`) — поэтому `Configure` внутри `Options(...)` всегда перекрывает конфигурацию.

## Дефолты

Компонент, регистрирующий temp-folder за пользователя, может засеять свойство на канале низшего приоритета через `Defaults(...)`; и значение из секции, и `Configure` из кода его перекрывают, поэтому дефолт никогда не перебивает явную настройку:

```csharp
builder.Services.AddSaTempFolder("uploads", b => b
    .Defaults(o => o.MaxAge = TimeSpan.FromDays(30))  // применяется, только если MaxAge больше нигде не задан
    .FromConfiguration("TempFolder"));
```

## Несколько инстансов

```csharp
builder.Services.AddSaTempFolder("uploads", b => b.FromConfiguration("TempFolder:Uploads"));
builder.Services.AddSaTempFolder("exports", b => b.Options(ob => ob.Configure(o => o.MaxAge = TimeSpan.FromMinutes(30))));

var uploads = sp.GetRequiredKeyedService<ITempFolder>("uploads");
var exports = sp.GetRequiredKeyedService<ITempFolder>("exports");
```

Каждый вызов получает собственный именованный экземпляр опций (секции и `Configure`-колбэки не накапливаются между регистрациями). Повторное использование имени падает с ошибкой сразу при регистрации.

## Переопределения из кода

```csharp
builder.Services.AddSaTempFolder("special", b => b
    .UseCleanupStrategy<EverythingExpiredStrategy>()  // перекрывает enum Cleanup
    .UseNamingStrategy<JobFolderNameStrategy>());     // перекрывает enum Naming
```

Переопределённый тип регистрируется как один экземпляр на регистрацию (его зависимости резолвятся из контейнера) и привязывается к ключевому слоту стратегий этого инстанса — состоятельная стратегия не переносит состояние между инстансами. Встроенные выбираются по enum-ам `Cleanup` / `Naming`: по умолчанию `AgeBased` + `GuidV7`, либо `AgeBased` + `Date` (с `FolderNameFormat`), если настроено:

```csharp
builder.Services.AddSaTempFolder("byday", b => b.Options(ob => ob.Configure(o =>
{
    o.Naming = TempFolderNamingKind.Date;      // папки вида "up_2026/10/08/14"
    o.FolderNameFormat = "yyyy/MM/dd/HH";      // любой формат даты/времени .NET
    o.FolderPrefix = "up_";                    // ложится на первый сегмент
})));
```

Формат рендерится инвариантной культурой по времени контейнера (`TimeProvider`, локальное время), а его форма проверяется вместе с префиксом — сломанный или инъекционный формат валит `OptionsValidationException` при резолве/старте.

## Справочник опций

| Опция | По умолчанию | Описание |
|---|---|---|
| `RootPath` | `Path.GetTempPath()` | Корневой каталог; относительные значения приводятся к полному пути до валидации. Если он совпадает с системным temp-каталогом, `FolderPrefix` обязан быть непустым — иначе очистка без области действия удалит чужие папки (в таком случае валидация падает). |
| `MaxAge` | 24 ч | Возраст, после которого подпапка считается просроченной (см. `AgeSource`). Должен быть положительным при включённой очистке; ноль при выключенной — допустим (TTL не задан). |
| `AgeSource` | `LastWriteTime` | `LastWriteTime` \| `CreationTime`. |
| `FolderPrefix` | `""` | Префикс имён создаваемых папок **и** фильтр очистки (простое имя — `.`/`..`, разделители и символы по [правилам путей](Paths-ru.md#правила-путей) запрещены). При `Naming = Date` ложится на первый сегмент датового пути (`up_` + `yyyy/MM/dd` → `up_2026/10/08`). Обязателен (непустой), когда `RootPath` — системный temp-каталог. |
| `FolderNameFormat` | `yyyy-MM-dd` | Формат даты/времени .NET, которым `Naming = Date` формирует имена папок — инвариантная культура, `TimeProvider` контейнера, локальное время. Работает с любым шаблоном (`yyyy-MM-dd/HH`, `yyyy/MM/dd`, `yyyyMMdd`, `yyyyMM/dd/HH` …); отрендеренная форма валидируется вместе с префиксом (сломанный формат, `..`, rooted-результат → `OptionsValidationException`). |
| `OverwriteFiles` | `true` | `WriteAsync` / `CopyFileAsync` заменяют существующий целевой файл; `false` → запись падает с `IOException`, оригинал остаётся нетронутым. |
| `MaxFoldersPerPass` | 100 | Потолок удалений за один проход очистки; обеспечивается инстансом, поэтому ограничивает и вывод пользовательской стратегии. |
| `CleanupInterval` | 1 ч | Период фоновой очистки инстанса. |
| `CleanupEnabled` | `true` | Удаляет ли инстанс просроченные подпапки вообще. `false` → цикл очистки не заводится, `CleanupExpiredAsync` возвращает `0`; учёт объёма и проверка свободного места продолжают работать. См. [как выключить очистку](Cleanup-ru.md#как-выключить-очистку). |
| `VolumeScanInterval` | `0` | Отдельный период сканирования объёма; `0` — только перед проходом очистки. |
| `MinFreeSpace` | `0` | Минимум свободных байт, который должен остаться на томе корня; `0` — проверка выключена, том никогда не опрашивается. Положительное → один замер раз в `FreeSpaceCheckInterval`, вызывающий `OnFreeSpaceReached` edge-триггером. |
| `FreeSpaceCheckInterval` | 24 ч | Период проверки свободного места; первый замер при старте хоста. Должен быть положительным при `MinFreeSpace > 0`; при выключенной проверке ноль допустим (значимое «не используется»). |
| `ReadOnly` | `false` | См. [режим read-only](Cleanup-ru.md#режим-read-only). |
| `TrackVolume` | `false` | Измерять и кэшировать размеры папок вообще. |
| `MaxTotalSize` | `0` | Лимит объёма в байтах; `0` — выключен. Превышение порождает только событие. |
| `TouchDebounce` | 5 с | Период тишины перед тем, как запись обновит маркеры активности цепочки папок (собственной директории файла и всех предков до корня). |
| `Cleanup` | `AgeBased` | Встроенная стратегия очистки, переопределяется `UseCleanupStrategy<T>()`. |
| `Naming` | `GuidV7` | `GuidV7` \| `Date` (с `FolderNameFormat`), переопределяется `UseNamingStrategy<T>()`. |
| `OnVolumeExceeded` | `null` | Код-only edge-событие объёма; из конфигурации не биндится. |
| `OnFreeSpaceReached` | `null` | Код-only edge-событие свободного места; из конфигурации не биндится. |

Максимальная задержка таймера составляет 4 294 967 294 мс. Ненулевой период фонового цикла должен быть не меньше 1 мс.

Валидация — явная, через `IValidateOptions` (`ValidateOnStart()`), а не `ValidateDataAnnotations()`: последнее помечено `RequiresUnreferencedCode` (IL2026) и ломает Native AOT.
