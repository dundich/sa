# Несколько расписаний и appsettings

[← Sa.Schedule](Readme-ru.md) · [English](Registration.md)

## Несколько расписаний (Keyed)

`AddSaSchedule` можно вызвать с именем расписания — тогда будет зарегистрировано **полностью независимое** расписание под этим DI-ключом: свои задачи, свои перехватчики, свои глобальные обработчики ошибок и собственный `ScheduleOptions` (привязывается из своего раздела конфигурации в свой именованный экземпляр опций). Разрешается оно как keyed-сервис:

```csharp
services.AddSaSchedule("reports", b =>
{
    b.UseHostedService()
     .AddJob<ReportGenerationJob>()
        .EveryHours(1);
});

services.AddSaSchedule("cleanup", b =>
{
    b.UseHostedService()
     .AddJob<CleanupJob>((sp, job) => job.EveryMinutes(5));
});

var reports = sp.GetRequiredKeyedService<IScheduler>("reports");
var cleanup = sp.GetRequiredKeyedService<IScheduler>("cleanup");
```

Каждое расписание — самодостаточное гнездо: `IScheduler`, `IScheduleSettings`, `IJobFactory`, `IJobErrorHandler` и именованный `ScheduleOptions` регистрируются keyed-сервисами под именем расписания, а каждая задача, перехватчик и обработчик ошибок попадает в свой слот. Задача одного расписания не видит настройки другого, и старт/стоп одного планировщика не затрагивает другой.

Всё остальное — `TimeProvider`, `IJobRunner`, `IServiceScopeFactory` — общее (unkeyed).

### Правила

- **Повторные вызовы с одним именем накапливаются.** Как и у keyless-перегрузки, несколько вызовов `AddSaSchedule("name", ...)` сворачивают свои задачи/перехватчики/обработчики в одно расписание — именно так библиотеки, добавляющие задачи, складываются в одно именованное расписание. Второй *configuring*-вызов (тот, чей builder вызывает `FromConfiguration(...)` или `Options(...)`) для того же имени бросает исключение — охрана ведётся по каждому имени отдельно, а не глобально.
- **Keyless-перегрузка регистрирует расписание по умолчанию.** Оно разрешается unkeyed (`GetRequiredService<IScheduler>()`) и дополнительно зарегистрировано keyed-алиасом под `Setup.DefaultName` (`"default"`), поэтому для него работает оба стиля разрешения. `AddSaSchedule(Setup.DefaultName, ...)` — это ровно keyless-вызов: отдельного keyed-расписания он **не** создаёт.
- **Некоторые библиотеки используют именованное расписание, а не расписание по умолчанию.** `AddDeliveryJob`, `AddPartCleaning` и `AddPartMigration` регистрируются в том расписании, к которому привязан вызывающий модуль. `Sa.Outbox` привязывает свои задачи доставки к собственному именованному расписанию (`OutboxScope.DefaultKey`, `"outbox"`), поэтому они никогда не пересекаются с расписанием приложения по умолчанию; партициальные модули регистрируются в расписании по умолчанию при прямом использовании и в именованном расписании вызывающего при использовании keyed-модуля.
- **Идентификаторы задач.** Явный `jobId` должен быть уникален в пределах расписания для разных типов задач — два разных типа с одним id дают `ArgumentException` (уже на этапе `AddSaSchedule`) с именами обоих типов. Регистрация *того же* типа с тем же id — штатный случай накопления: задачи сливаются в одну. Без `jobId` генерируется уникальный id на каждую регистрацию.
- **`IValidateOptions<ScheduleOptions>` выполняется для каждого именованного экземпляра опций**, поэтому валидация для каждого расписания работает так же, как для расписания по умолчанию.

```csharp
// Именованные опции для каждого расписания, каждый привязан к своему разделу
services.AddSaSchedule("a", b =>
{
    b.AddJob<JobA>().WithName("JA").EveryMinutes(1);
    b.FromConfiguration("ScheduleA");       // привязывает ScheduleOptions("a")
    b.Options(o => o.Configure(...));        // тот же конвейер, что и у keyless-перегрузки
});
```

## Конфигурация через appsettings.json

Задачи обычно настраиваются в коде (Builder API выше), но их можно вести и из конфигурационного файла. `AddSaSchedule` привязывает необязательный раздел — записанный через `b.FromConfiguration("Schedule")` в том же `configure`-делегате — к `ScheduleOptions` стандартным конвейером `Microsoft.Extensions.Options`, и его значения применяются **поверх** задач, зарегистрированных в коде — конфигурация важнее, в обе стороны (включая `Disabled: false`, которое включает задачу, отключённую в коде через `Disable()`).

```csharp
services.AddSaSchedule(
    configure: b =>
    {
        b.UseHostedService();
        b.AddJob<Heartbeat>().WithName("Heartbeat").EverySeconds(30);
        b.AddJob<SlowReport>().WithName("SlowReport").EverySeconds(2);
        b.AddJob<NightlyCleanup>().WithName("NightlyCleanup").EveryMinutes(15);
        b.FromConfiguration("Schedule");
    });
```

```json
{
  "Schedule": {
    "Jobs": {
      "Heartbeat":      { "Every": "00:00:02" },
      "SlowReport":     { "Disabled": true },
      "NightlyCleanup": { "Cron": "0 3 * * *" }
    }
  }
}
```

`Heartbeat` теперь выполняется каждые 2 секунды (было 30), `SlowReport` молчит (было каждые 2 с), `NightlyCleanup` работает по cron в 03:00 (было каждые 15 минут).

Тот же делегат `configure` владеет и конвейером настроек — `.Options(...)` отдаёт стандартный
`OptionsBuilder<ScheduleOptions>`, так что для всего один канал конфигурации:

```csharp
services.AddSaSchedule(
    configure: b =>
    {
        b.AddJob<Heartbeat>().WithName("Heartbeat").EverySeconds(30);
        b.FromConfiguration("Schedule");
        b.Options(o => o                             // escape hatch — перебивает конфиг
            .Configure(x => x.TimeZone = "UTC")
            .Validate(x => x.Jobs.Count <= 32, "Не больше 32 задач в конфигурации."));
    });
```

### Параметры задачи

| Свойство | Тип | Действие |
|---|---|---|
| `ScopeLifetime` | `JobScopeLifetime?` | `PerRun` / `PerIteration` |
| `HistoryCapacity` | `int?` | Неотрицательный лимит снимков на слот. Ноль отключает историю |
| `Disabled` | `bool?` | `true` останавливает задачу; `false` включает задачу, отключённую в коде |
| `Immediate` | `bool?` | `true` запускает задачу на первом тике, не дожидаясь тайминга; `false` отменяет `StartImmediate()` из кода |
| `IsRunOnce` | `bool?` | `true` — задача выполняется ровно один раз и больше не запускается; `false` возвращает периодическое расписание задачи, заданной через `RunOnce()` |
| `Cron` | `string?` | cron-выражение — 5 полей либо 6 с секундами впереди — заменяет любой тайминг из кода |
| `Every` | `TimeSpan?` | интервал — заменяет любой тайминг из кода |
| `TimeZone` | `string?` | часовой пояс, в котором читается `Cron` задачи (id IANA или Windows), переопределяет кодовую зону или общий `ScheduleOptions.TimeZone` |
| `InitialDelay` | `TimeSpan?` | задержка перед первым запуском |
| `ConcurrencyLimit` | `int?` | сколько слотов активно работает в любой момент; не отрицательное; планировщик обрезает его до `MaxConcurrency` |
| `MaxConcurrency` | `int?` | абсолютное количество предзарезервированных слотов; не меньше 1 |

Все необязательные: свойство, отсутствующее в конфигурации, не трогает кодовое значение. `Cron` и `Every` взаимоисключающи — заданы оба — ошибка валидации, как и отрицательное `ConcurrencyLimit`, `MaxConcurrency` меньше 1 и cron-выражение, которое физически не может сработать (например `0 0 31 4 *`; см. [строгую валидацию календаря](./Cron/CRON-ru.md#строгая-валидация-календаря)). `TimeSpan` — в константной форме `[d.]hh:mm:ss`: `00:05:00` — это пять **минут**, `00:00:30` — тридцать **секунд**.

### Как задача сопоставляется со своим разделом

Задача сопоставляется со записью `Jobs:<ключ>` по имени (`WithName(...)`), а при его отсутствии — по `typeof(Job).FullName`. **Переименование задачи в коде молча «отклеивает» её от раздела.** Записи, чей ключ не соответствует ни одной зарегистрированной задаче, — и неизвестные имена свойств внутри задачи — игнорируются.

### Приоритет и валидация

В рамках одной задачи порядок: регистрация в коде → привязка раздела → ваш `Options(...)`-колбэк (`b.Options(o => ...)` на том же билдере), поэтому `Configure` в нём имеет последнее слово над файлом. `ValidateOnStart()` превращает некорректное значение в `OptionsValidationException` при старте хоста, и та же проверка срабатывает при первом чтении options — так ошибка конфигурации всплывает сразу, а не внутри задачи.

Полный работающий пример — в [`Samples/Schedule.Configuration.Console`](../../../Samples/Schedule.Configuration.Console).
