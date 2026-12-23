# Управление задачами во время работы

[← Sa.Schedule](Readme-ru.md) · [English](Runtime.md)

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

## Лучшие практики

1. **Всегда используйте `UseHostedService()`** — интеграция с жизненным циклом Generic Host
2. **Предпочитайте типизированные задачи lambda-задачам** — лучшая тестируемость и разрешение DI
3. **Устанавливайте `ConcurrencyLimit` appropriately** — не перегружайте downstream-системы
4. **Используйте `DoSuppressError` для транзитных сбоев** — не падайте на восстанавливаемых ошибках
5. **Добавляйте перехватчики для сквозных задач** — логирование, метрики, распределённый трейсинг
6. **Мониторьте через `IJobScheduler.IsStarted` и `ActiveSlots`** — интегрируйте с health checks
7. **Используйте `OnceIn(TimeSpan)` для миграционных задач** — выполнить один раз после задержки деплоя
8. **Отключайте задачи вместо удаления** — полезно для feature flags и постепенного rollout

## Возможности

- **[Периодические и однократные задачи](Jobs-ru.md#определение-задач-jobs)** — `EveryMinutes`, `EveryHours`, `RunOnce` и т.д.
- **[Cron-расписание](Jobs-ru.md#cron-расписание)** — 5-полевые выражения либо 6 полей с секундами впереди.
- **[Динамический параллелизм](Failures-ru.md#модель-параллелизма)** — меняйте `ConcurrencyLimit` на лету.
- **[Стратегии восстановления](Failures-ru.md#обработка-ошибок)** — подавление ошибок, остановка конкретной задачи или всего приложения.
- **[Перехватчики](Failures-ru.md#перехватчики-interceptors)** — chain-of-responsibility для логирования, метрик, трейсинга.
- **[Lambda-задачи](Jobs-ru.md#lambda-задачи)** — анонимные делегаты без отдельных классов.
- **[Корректное завершение](#управление-во-время-выполнения)** — graceful shutdown с настраиваемым таймаутом.
- **[Scoped-сервисы](Jobs-ru.md#определение-задач-jobs)** — область DI на запуск слота или на итерацию.
- **[Несколько независимых расписаний](Registration-ru.md#несколько-расписаний-keyed)** — несколько именованных (keyed) расписаний в одном контейнере, каждое со своими задачами, опциями, перехватчиками и обработчиками.
