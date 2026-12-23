# Планировщик и очереди задач

[← Быстрый старт — примеры](README-ru.md) · [English](Background.md)

## 6. Schedule.Console

Демонстрирует `Sa.Schedule` — планировщик задач с стратегиями обработки ошибок.

### Что делает

1. Спрашивает, запускать как hosted service (Y/n).
2. Регистрирует `SomeJob`, который выполняется каждые 2 секунды и останавливает себя при ошибке.
3. Добавляет interceptor, который логирует `<beg>` / `<end>` вокруг каждого выполнения.
4. Через 5с останавливает планировщик, ждёт 2с, затем перезапускает.
5. Через 30с отменяет всё.

### Запуск

```powershell
# Интерактивный: нажмите 'n' для standalone режима или 'y' для hosted service
dotnet run --project Schedule.Console
```

### Ожидаемый вывод (standalone режим)

```
Hello, Schedule! As host service (Y/n): n

<beg>
2026-07-01T... 0: Some 2
<end>
<beg>
2026-07-01T... 1: Some 2
<end>
err 0
err 1
*** stopped & start after 2 sec
<beg>
2026-07-01T... 0: Some 2
<end>
*** cancelled on timeout
*** THE END ***
```

## 7. WorkQueue.Console

Демонстрирует `Sa.Utils.WorkQueue` — очерёдную систему с ограниченным параллелизмом, back-pressure и динамическим изменением параллелизма на лету.

### Что делает

1. Создаёт `SaWorkChannel<int>` с начальным лимитом параллелизма 3 и максимумом 8.
2. Закладывает пачку из 10 элементов.
3. Пока элементы идут, меняет параллелизм с 3 на 6 и обратно на 2.
4. Ждёт завершения, выводит количество обработанных элементов.
5. Корректно завершает работу — завершающиеся элементы добираются, оставшиеся помечаются как `Faulted`.

### Запуск

```powershell
dotnet run --project WorkQueue.Console
```

### Ожидаемый вывод

```
=== Sa.WorkQueue sample ===
Enqueued 10 items, concurrency = 3
[8] #1 started
[8] #1 -> Running
...
Scaled up -> concurrency = 6
Scaled down -> concurrency = 2
Processed 10 items, queue is idle: True
Enabled after shutdown: False
*** THE END ***
```

## 9. Schedule.Configuration.Console

`Sa.Schedule`, где задачи объявлены в коде, а затем переопределяются по времени и отключаются из `appsettings.json` — конфигурация важнее кода, пересборка не нужна.

### Что делает

1. Объявляет три задачи в коде со значениями по умолчанию: `Heartbeat` каждые 30с, `SlowReport` каждые 2с, `NightlyCleanup` каждые 15 минут.
2. Вызывает `FromConfiguration("Schedule")`, и секция `Schedule:Jobs` переопределяет их:
   - `Heartbeat` → каждые 2с и запуск сразу при старте (`Immediate`);
   - `SlowReport` → `Disabled`;
   - `NightlyCleanup` → cron `0 3 * * *`.
3. Печатает связанные опции и работает 12 секунд, чтобы переопределение было видно.

### Запуск

```powershell
dotnet run --project Schedule.Configuration.Console
```

### Ожидаемый вывод

```
appsettings.json (Schedule:Jobs) — the code defaults above are overridden:
  Heartbeat        Immediate=True  Every=00:00:02
  SlowReport       Disabled=True
  NightlyCleanup   Cron=0 3 * * *
```
