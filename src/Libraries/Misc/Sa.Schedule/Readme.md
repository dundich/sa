# Sa.Schedule

[Русский](Readme-ru.md)

A .NET task scheduler — periodic and one-shot jobs, dynamic concurrency control, error recovery strategies, interceptors, and graceful shutdown.

## Installation

```bash
dotnet add package Sa.Schedule
```

## Run a job every five seconds

In a .NET 10 console project also install `Microsoft.Extensions.Hosting`. Run the following `Program.cs` and watch the timestamps until you press Ctrl+C.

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

`StartImmediate()` runs the first iteration at startup. Choose `JobScopeLifetime.PerIteration` when each iteration needs fresh scoped dependencies such as a DbContext.

## Guides

[Browse the guides on GitHub](https://github.com/dundich/Sa/tree/main/src/Libraries/Misc/Sa.Schedule)

- [Define jobs and choose a schedule](Jobs.md)
- [Lambda jobs with DI — Run and RunWithContext](Jobs.md#lambda-jobs)
- [Configure multiple schedules and appsettings](Registration.md)
- [Limit concurrency and handle failures](Failures.md)
- [Pause, resume and monitor jobs](Runtime.md)

## License

MIT
