# Sa.Schedule

[English](Readme.md)

Планировщик задач для .NET — периодические и однократные задачи, динамический контроль параллелизма, стратегии восстановления, перехватчики, корректное завершение.

## Установка

```bash
dotnet add package Sa.Schedule
```

## Запуск задачи каждые пять секунд

В консольном проекте .NET 10 также установите `Microsoft.Extensions.Hosting`. Запустите этот `Program.cs`. В консоли появятся отметки времени. Для остановки нажмите Ctrl+C.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sa.Schedule;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSaSchedule(schedule =>
{
    schedule.UseHostedService();
    schedule.AddJob<Heartbeat>().EverySeconds(5).StartImmediate();
});
using var host = builder.Build();
await host.RunAsync();

public sealed class Heartbeat : IJob
{
    public Task ExecuteAsync(IJobContext context, CancellationToken cancellationToken)
    {
        Console.WriteLine(DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }
}
```

`StartImmediate()` запускает первую итерацию при старте. Выбирайте `JobScopeLifetime.PerIteration`, если на каждой итерации нужны новые scoped-зависимости, например DbContext.

## Оглавление

- [Задачи, интервалы и cron](Jobs-ru.md)
- [Lambda-задачи с DI — Run и RunWithContext](Jobs-ru.md#lambda-задачи)
- [Несколько расписаний и appsettings](Registration-ru.md)
- [Параллелизм и обработка ошибок](Failures-ru.md)
- [Управление задачами во время работы](Runtime-ru.md)

## Лицензия

MIT
