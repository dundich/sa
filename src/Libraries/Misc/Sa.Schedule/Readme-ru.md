# Sa.Schedule

**Русский** | [English](Readme.md)

Планировщик задач для .NET — периодические и однократные задачи, динамический контроль параллелизма, стратегии восстановления, перехватчики, корректное завершение.

---

## Содержание

- [Возможности](#возможности)
- [Быстрый старт](#быстрый-старт)
- [Несколько расписаний (Keyed)](#несколько-расписаний-keyed)
  - [Правила](#правила)
- [Определение задач (Jobs)](#определение-задач-jobs)
  - [Lambda-задачи](#lambda-задачи)
- [Конфигурация задач (Builder API)](#конфигурация-задач-builder-api)
  - [Задачи без тайминга](#задачи-без-тайминга)
- [Конфигурация через appsettings.json](#конфигурация-через-appsettingsjson)
  - [Параметры задачи](#параметры-задачи)
  - [Как задача сопоставляется со своим разделом](#как-задача-сопоставляется-со-своим-разделом)
  - [Приоритет и валидация](#приоритет-и-валидация)
- [Cron-расписание](#cron-расписание)
- [Модель параллелизма](#модель-параллелизма)
- [Обработка ошибок](#обработка-ошибок)
  - [Действия обработки ошибок](#действия-обработки-ошибок)
  - [Глобальный обработчик ошибок](#глобальный-обработчик-ошибок)
  - [Сбои вне итерации](#сбои-вне-итерации)
  - [JobException](#jobexception)
- [Перехватчики (Interceptors)](#перехватчики-interceptors)
- [Управление во время выполнения](#управление-во-время-выполнения)
  - [IScheduler](#ischeduler)
  - [IJobScheduler](#ijobscheduler)
- [Лучшие практики](#лучшие-практики)
- [Лицензия](#лицензия)

## Возможности

- **[Периодические и однократные задачи](#определение-задач-jobs)** — `EveryMinutes`, `EveryHours`, `RunOnce` и т.д.
- **[Cron-расписание](#cron-расписание)** — 5-полевые выражения либо 6 полей с секундами впереди.
- **[Динамический параллелизм](#модель-параллелизма)** — меняйте `ConcurrencyLimit` на лету.
- **[Стратегии восстановления](#обработка-ошибок)** — подавление ошибок, остановка конкретной задачи или всего приложения.
- **[Перехватчики](#перехватчики-interceptors)** — chain-of-responsibility для логирования, метрик, трейсинга.
- **[Lambda-задачи](#lambda-задачи)** — анонимные делегаты без отдельных классов.
- **[Корректное завершение](#управление-во-время-выполнения)** — graceful shutdown с настраиваемым таймаутом.
- **[Scoped-сервисы](#определение-задач-jobs)** — область DI на запуск слота или на итерацию.
- **[Несколько независимых расписаний](#несколько-расписаний-keyed)** — несколько именованных (keyed) расписаний в одном контейнере, каждое со своими задачами, опциями, перехватчиками и обработчиками.

---

## Быстрый старт

```csharp
var builder = Host.CreateEmptyApplicationBuilder(args);

builder.Services.AddSaSchedule(b =>
{
    b.UseHostedService()
     .AddJob<CleanupJob>((sp, job) =>
     {
         job.EveryMinutes(5)
            .WithName("Database cleanup")
            .WithConcurrencyLimit(2)
            .ConfigureErrorHandling(err => err
                .ThenAbortJob());
     })
     .AddJob<ReportGenerationJob>(jobId: Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7"))
        .EveryHours(1)
        .StartImmediate();
});

var app = builder.Build();
await app.RunAsync();
```

---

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

---

## Определение задач (Jobs)

Задачи реализуют интерфейс `IJob`:

```csharp
public class CleanupJob : IJob
{
    private readonly ILogger<CleanupJob> _logger;
    private readonly IDbConnection _db;

    public CleanupJob(ILogger<CleanupJob> logger, IDbConnection db)
    {
        _logger = logger;
        _db = db;
    }

    public async Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Running cleanup — iteration #{Num}", context.NumIterations);
        await _db.ExecuteAsync("DELETE FROM temp_table WHERE created_at < @now",
            new { now = DateTimeOffset.UtcNow }, cancellationToken);
    }
}
```

По умолчанию `PerRun` создаёт область DI на слот перед первым выполнением и сохраняет её на паузе. Выберите `PerIteration`, если каждой итерации нужны новый экземпляр задачи, scoped-перехватчики и зависимости, например DbContext. После обработки ошибок планировщик дожидается освобождения области до следующего ожидания или итерации. Singleton-сервисы остаются общими. Счётчики и история сохраняются на уровне слота. При превышении таймаута остановки работающая задача сохраняет область до выхода.

```csharp
services.AddSaSchedule(b => b.AddJob<ReportJob>()
    .WithScopeLifetime(JobScopeLifetime.PerIteration)
    .WithHistoryCapacity(10)
    .EveryMinutes(5));
```

См. [замеры аллокаций](../../../Benchmarks/Sa.Schedule.Benchmarks/Readme.md).

### Lambda-задачи

Для быстрых одноразовых задач без выделенного класса:

```csharp
b.AddJob((context, ct) =>
{
    Console.WriteLine($"Hello at {context.ExecuteAt}");
    return Task.CompletedTask;
}, jobId: Guid.NewGuid())
 .EverySeconds(10);
```

---

## Конфигурация задач (Builder API)

| Метод | Описание |
|-------|----------|
| `.WithName(string)` | Человекочитаемое имя задачи |
| `.StartImmediate()` | Выполнить при старте без ожидания интервала |
| `.RunOnce()` | Выполнить ровно один раз, затем навсегда остановиться |
| `.WithInitialDelay(TimeSpan)` | Задержка перед первым выполнением |
| `.EveryTime(TimeSpan, string?)` | Периодический интервал с опциональным именем тайминга |
| `.EverySeconds(int)` | Утилита для секунд |
| `.EveryMinutes(int)` | Утилита для минут |
| `.EveryHours(int)` | Утилита для часов |
| `.EveryDays(int)` | Утилита для дней |
| `.OnceIn(TimeSpan)` | Выполнить один раз после задержки |
| `.WithCron(string, string?)` | Расписание через cron-выражение (минута час деньМесяца месяц деньНедели) |
| `.WithTimeZone(TimeZoneInfo)` / `.WithTimeZone(string id)` | Часовой пояс, в котором читается cron-выражение — «0 9 * * *» означает 9:00 там, где вы живёте. Id IANA (`Europe/Moscow`) или Windows (`Russian Standard Time`); интервалы не затрагиваются. Не задано = UTC |
| `.WithScopeLifetime(JobScopeLifetime)` | Область DI на запуск слота (по умолчанию) или на итерацию |
| `.WithHistoryCapacity(int)` | Хранить N предыдущих контекстов в стеке для отладки |
| `.WithTag(object)` | Прикрепить произвольные метаданные |
| `.WithConcurrencyLimit(int)` | Количество одновременных выполнений |
| `.WithMaxConcurrency(int)` | Максимальное количество зарезервированных слотов |
| `.WithShutdownTimeout(TimeSpan)` | Как долго `StopAsync` ждёт завершения выполняющихся итераций (по умолчанию 30 сек) |
| `.Disable()` | Зарегистрировать, но не запускать |
| `.Merge(IJobProperties)` | Объединить с другой конфигурацией |
| `.ConfigureErrorHandling(Action<IJobErrorHandlingBuilder>)` | Политика восстановления после ошибок |

### Задачи без тайминга

Задача, зарегистрированная без тайминга (`Every*`/`WithCron`), — это не ошибка: она выполняется **бэк-то-бэк** — следующий запуск начинается сразу после окончания предыдущего, без паузы между ними. Такой режим нужен для частых операций, которые сами себя таймят собственным wait внутри `IJob.ExecuteAsync` (разбор очереди, опрос канала). Если блокироваться нечему — задача крутит CPU вхолостую: дайте ей тайминг или сделайте внутренний wait блокирующим.

---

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

---

## Cron-расписание

5-полевое выражение: `минута час деньМесяца месяц деньНедели`; добавьте поле секунд впереди для секундной точности (`секунда минута час деньМесяца месяц деньНедели`). Поддерживаются `*`, `,`, `-`, `/`.

- [Detailed Cron documentation (RU)](./Cron/CRON-ru.md)

```csharp
b.AddJob<DailyReport>().WithCron("0 9 * * *");       // Каждый день в 9:00
b.AddJob<HealthCheck>().WithCron("*/15 * * * *");    // Каждые 15 минут
b.AddJob<WeekdayCleanup>().WithCron("30 14 * * 1-5"); // Будни в 14:30
```

По умолчанию выражение вычисляется по часам планировщика (**UTC**). `WithTimeZone` заставляет читать его по «стенным часам» локальной зоны — выражение означает «9:00 там, где вы живёте», а переход на летнее время сдвигает момент на величину перехода, а не на целый час:

```csharp
b.AddJob<DailyReport>().WithCron("0 9 * * *").WithTimeZone("Europe/Moscow");
```

То же самое доступно из конфигурации через `ScheduleOptions.TimeZone` (для всех задач) или через опцию `TimeZone` задачи. Зона касается только cron-тайминга — интервалы `Every*` являются длительностями и не зависят от неё.

---

## Модель параллелизма

- **`ConcurrencyLimit`** — сколько слотов выполняют задачу одновременно. Каждый слот ведёт **свой собственный цикл**, поэтому задача с таймингом и лимитом 3 выполняется три раза за каждое срабатывание (ежедневная cron-задача с лимитом 3 сработает трижды в это время). Меняется на ходу через `IJobScheduler.ConcurrencyLimit`.
- **`MaxConcurrency`** — общее количество предзарезервированных слотов. `ConcurrencyLimit ≤ MaxConcurrency`.
- **Значения по умолчанию** — если `MaxConcurrency` не задан, он равен эффективному `ConcurrencyLimit` (то есть одного `WithConcurrencyLimit(5)` достаточно для выделения 5 слотов); если не задано ни то, ни другое, оба равны **1**. Незаданный `ConcurrencyLimit` по умолчанию равен 1, даже если `MaxConcurrency` больше (слоты предзарезервированы, но активен только один).
- **Динамическая корректировка приостанавливает/возобновляет уже выделенные слоты** — они никогда не пересоздаются. Слот, выполняющий итерацию в момент снижения лимита, доделывает её и затем ждёт; повышение лимита снова его возобновляет. `ConcurrencyLimit = 0` ставит задачу на паузу, оставляя `IsStarted == true`.
- `AllocatedSlots` учитывает все слоты, включая приостановленные и завершающиеся. `ActiveSlots` учитывает слоты, которым разрешён запуск, в том числе ожидающие расписания. Приостановленный слот может ещё завершать итерацию.

---

## Обработка ошибок

> **Примечание о миграции (0.22 → следующая версия):** политика повторов уровня задачи удалена. `IfErrorRetry`, `IJobErrorHandling.RetryCount` / `HasRetryAttempts`, `IJobContext.FailedRetries` и `IJobSnapshot.FailedRetries` больше не существуют, а прежний неявный retry по умолчанию (2 попытки) убран. Не подавленная ошибка теперь сразу передаётся глобальному обработчику и действию уровня задачи при первом же сбое — с действием по умолчанию `CloseApplication` это немедленно останавливает приложение. Если задаче нужны повторы, реализуйте их внутри самой задачи (или через interceptor), а не в политике ошибок.

Каждая задача определяет свою собственную политику ошибок:

```csharp
.ConfigureErrorHandling(err => err
    .DoSuppressError(ex => ex is TimeoutException)  // Подавить таймауты молча
    .ThenAbortJob())                  // Остановить только эту задачу
```

### Действия обработки ошибок

| Действие | Поведение |
|----------|----------|
| `CloseApplication` | Остановить всё приложение через `IHostApplicationLifetime.StopApplication()` (**по умолчанию**) |
| `AbortJob` | Остановить только текущую задачу; другие продолжат работу |
| `StopAllJobs` | Остановить все задачи **того же расписания** — keyed-расписание останавливает только свои задачи |

### Глобальный обработчик ошибок

Зарегистрируйте глобальный обработчик — он выполняется до выбора действия на уровне задачи:

```csharp
b.AddErrorHandler((context, exception) =>
{
    // Верните true для поглощения (подавления) ошибки
    // Верните false, чтобы передать обработку на уровень задачи
    if (exception is InvalidOperationException)
    {
        context.Logger.LogWarning("Known issue: {Msg}", exception.Message);
        return true;
    }
    return false;
});
```

`exception` — то самое исключение, которое выбросила задача (тот же объект видит предикат
suppress). Обёртка `JobException` со снапшотом контекста доступна как `context.LastError`.

Обработчики накапливаются: если их зарегистрировано несколько — в том числе из разных вызовов
`AddSaSchedule` — ошибка считается поглощённой, как только **любой** из них вернул `true`.
Только когда все обработчики вернули `false`, решение принимает политика уровня задачи.
Ошибки, подавленные через `DoSuppressError`, до обработчика не доходят.

### Сбои вне итерации

Сбой, который произошёл не в `IJob.ExecuteAsync`, останавливает **всю** задачу (все её слоты),
а не только один слот:

- задачу или интерсептор, которые не удалось создать, — пишем в лог и останавливаем задачу;
- бросающий исключение кастомный `IJobTiming` (и любой другой сбой уровня цикла) — один раз
  передаём в политику ошибок задачи и останавливаем её; цикл не перезапускаем, потому
  что состояние цикла уже неизвестно.

Ни один из этих случаев не считается **естественным завершением**, поэтому у `RunOnce`-задачи
её единственный запуск сохраняется, и после исправления причины задачу можно запустить снова.

### JobException

Когда задача выбрасывает исключение, оно оборачивается в `JobException`, содержащий:
- `JobContext` — полный контекст в момент сбоя
- `ContextSnapshot` — лёгкий снимок (скалярные свойства + глубина стека), избегает дорогого глубокого клонирования
- `InnerException` — оригинальное исключение

---

## Перехватчики (Interceptors)

Перехватчики оборачивают каждое выполнение задачи, реализуя chain-of-responsibility:

```csharp
public class LoggingInterceptor : IJobInterceptor
{
    private readonly ILogger<LoggingInterceptor> _logger;

    public LoggingInterceptor(ILogger<LoggingInterceptor> logger)
        => _logger = logger;

    public async Task OnHandleAsync(IJobContext context, Func<Task> next, object? key, CancellationToken ct)
    {
        _logger.LogInformation("[{Job}] Starting", context.JobName);
        var sw = Stopwatch.StartNew();
        try
        {
            await next();
            sw.Stop();
            _logger.LogInformation("[{Job}] Completed in {Ms}ms", context.JobName, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "[{Job}] Failed after {Ms}ms", context.JobName, sw.ElapsedMilliseconds);
            throw;
        }
    }
}

// Регистрация глобально
b.AddInterceptor<LoggingInterceptor>();
```

Можно зарегистрировать несколько перехватчиков — первый зарегистрированный становится внешней обёрткой, последний добавленный — внутренней (ближайшей к задаче); `OnHandle` вызывается в порядке регистрации.

---

## Управление во время выполнения

Получите доступ к планировщику через DI:

```csharp
public class Controller
{
    private readonly IScheduler _scheduler;

    public Controller(IScheduler scheduler)
        => _scheduler = scheduler;

    public async Task RestartAll(CancellationToken cancellationToken)
    {
        var count = await _scheduler.RestartAsync(cancellationToken);
        Console.WriteLine($"Restarted {count} jobs");
    }

    public async Task StopAll()
        => await _scheduler.StopAsync();

    public void ChangeConcurrency(Guid jobId, int newLimit)
    {
        var schedule = _scheduler.GetJob(jobId);
        schedule?.ConcurrencyLimit = newLimit;
    }
}
```

**Переход с 0.21**. Первый токен в `StartAsync` и `RestartAsync` теперь управляет только запуском. Чтобы сохранить прежнее поведение, замените `StartAsync(ct)` на `StartAsync(lifetimeToken: ct)`. Независимые сроки задаются через `StartAsync(startupToken, lifetimeToken)`. Отмена запуска сохраняет уже запущенные задачи. Вызов `RestartAsync` с заранее отменённым токеном оставляет работающие задачи без изменений. Отмена `StopAsync(ct)` прерывает ожидание. Остановка продолжается в пределах таймаута задачи.

Замените `GetSchedule` на `GetJob`, `StartChangeToken` на `GetStoppedToken`, `QueueTasks` на `AllocatedSlots`, `Disabled()` на `Disable()`, а `WithContextStackSize` / `ContextStackSize` на `WithHistoryCapacity` / `HistoryCapacity`.

### IScheduler

| Член | Описание |
|------|----------|
| `Settings` | Настройки на весь план |
| `Jobs` | Коллекция `IJobScheduler` |
| `StartAsync(startupToken, lifetimeToken)` | Запустить все незаблокированные задачи |
| `RestartAsync(startupToken, lifetimeToken)` | Остановить + перезапустить запущенные задачи; возвращает число реально перезапущенных (остановленные не поднимаются; задача, которую не удалось перезапустить, логируется и пропускается) |
| `StopAsync(ct)` | Корректная остановка; ждёт завершения выполняющихся итераций до таймаута shutdown каждой задачи (по умолчанию 30 сек) |
| `GetJob(id)` | Найти конкретный планировщик задач |

### IJobScheduler

| Член | Описание |
|------|----------|
| `JobId` | Уникальный идентификатор |
| `IsStarted` | Запущена ли задача в данный момент |
| `ActiveSlots` | Слоты, которым разрешён запуск |
| `AllocatedSlots` | Все занятые слоты, включая приостановленные |
| `ConcurrencyLimit` | Получить/установить активный параллелизм |
| `GetStoppedToken()` | Срабатывает, когда работающая задача останавливается; не срабатывает, пока задача уже остановлена (перехода нет — для наблюдения за более поздним запуском опрашивайте `IsStarted`) |
| `StartAsync(startupToken, lifetimeToken)` | Запустить эту задачу |
| `StopAsync(ct)` | Остановить с таймаутом |

---

## Лучшие практики

1. **Всегда используйте `UseHostedService()`** — интеграция с жизненным циклом Generic Host
2. **Предпочитайте типизированные задачи lambda-задачам** — лучшая тестируемость и разрешение DI
3. **Устанавливайте `ConcurrencyLimit` appropriately** — не перегружайте downstream-системы
4. **Используйте `DoSuppressError` для транзитных сбоев** — не падайте на восстанавливаемых ошибках
5. **Добавляйте перехватчики для сквозных задач** — логирование, метрики, распределённый трейсинг
6. **Мониторьте через `IJobScheduler.IsStarted` и `ActiveSlots`** — интегрируйте с health checks
7. **Используйте `OnceIn(TimeSpan)` для миграционных задач** — выполнить один раз после задержки деплоя
8. **Отключайте задачи вместо удаления** — полезно для feature flags и постепенного rollout

---

## Лицензия

MIT
