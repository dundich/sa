# Задачи, интервалы и cron

[← Sa.Schedule](Readme-ru.md) · [English](Jobs.md)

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

Если нужны только сервисы и токен отмены, используйте `Run`. Для доступа к номеру итерации, истории или логгеру выберите `RunWithContext`.

```csharp
services.AddSingleton(TimeProvider.System);
services.AddScoped<ICleanup, Cleanup>();
services.AddSaSchedule(b =>
{
    b.UseHostedService();

    b.AddJob()
        .Run<ICleanup>((cleanup, ct) => cleanup.DeleteExpiredAsync(ct))
        .WithScopeLifetime(JobScopeLifetime.PerIteration)
        .EveryMinutes(5);

    b.AddJob()
        .RunWithContext<ICleanup, TimeProvider>((ctx, cleanup, clock, ct) =>
            cleanup.ReportAsync(ctx.NumIterations, clock.GetUtcNow(), ct))
        .EveryHours(1);
});
```

- После `AddJob()` или `AddJob(jobId)` вызовите один раз `Run` или `RunWithContext`, затем задайте расписание.
- Обработчик возвращает `Task`. Если нужен `IJobContext`, он идёт первым. Далее идут от нуля до четырёх сервисов в порядке параметров типа, последним — `CancellationToken`.
- Сервисы берутся из scope задачи. По умолчанию каждый параллельный слот повторно использует свои scoped-сервисы. Для нового экземпляра на каждой итерации укажите `PerIteration`.
- Встроенный DI проверяет регистрации при построении настроек включённых задач. Экземпляры создаются при выполнении.

Без сервисов можно писать `b.AddJob().Run(ct => PingAsync(ct))`. Для обработчика с контекстом по-прежнему доступна короткая запись `b.AddJob((ctx, ct) => PingAsync(ctx, ct))`.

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
