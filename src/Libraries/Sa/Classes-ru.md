# Блокировки, повторы и вспомогательные классы

[← Sa — Общие утилиты](Readme-ru.md) · [English](Classes.md)

## Классы (пространство имён `Sa.Classes`)

### LockRenewer

Автоматическое продление блокировки с настраиваемым интервалом продления на основе `PeriodicTimer`.

| Метод | Описание |
|--------|-------------|
| `KeepLocked(TimeSpan, Func<CancellationToken, Task>, bool, CancellationToken)` | Запускает фоновую задачу, периодически продлевающую блокировку. Возвращает `IAsyncDisposable` для корректного завершения. |
| `WaitForConditionAsync(Func<CancellationToken, Task<bool>>, TimeSpan, TimeSpan?, CancellationToken)` | Опрашивает предикат, пока он не вернёт `true`, не истечёт таймаут или не поступит запрос на отмену. |

```csharp
var disposable = LockRenewer.KeepLocked(
    lockExpiration: TimeSpan.FromSeconds(30),
    extendLocked: ct => db.ExtendLockAsync(resourceId, ct),
    blockImmediately: true);

// ... позже
await disposable.DisposeAsync();
```

### MurmurHash3

Компактная быстрая хеш-функция для идентификации типов и партиционирования.

| Метод | Описание |
|--------|-------------|
| `Hash32(ReadOnlySpan<byte>, uint)` | Вычисляет 32-битный хеш MurmurHash3 с заданным seed. Удобно со stackalloc. |

```csharp
var bytes = Encoding.UTF8.GetBytes("partition-key");
uint hash = MurmurHash3.Hash32(bytes, seed: 0);
int partitionIndex = (int)(hash % numberOfPartitions);
```

### Retry

Хелперы повторных попыток с четырьмя стратегиями: **Constant**, **Linear**, **Exponential** и **Jitter** (декоррелированный джиттер в стиле Azure).

#### Стратегии

| Стратегия | Параметры | Поведение |
|----------|------------|----------|
| `Constant` | `delay`, `fastFirst` | Фиксированная задержка между попытками. `fastFirst: true` пропускает начальную задержку. |
| `Linear` | `firstDelay`, `increment`, `maxDelay`, `count` | Задержка растёт линейно: `firstDelay + n * increment`, ограничена `maxDelay`. |
| `Exponential` | `firstDelay`, `factor`, `maxDelay`, `count` | Задержка удваивается с каждой попыткой: `firstDelay * factor^n`, ограничена `maxDelay`. |
| `Jitter` | `strategy`, `jitterSpan` | Добавляет случайный +/- джиттер к задержке любой стратегии. |

#### Выполнение

| Метод | Описание |
|--------|-------------|
| `WaitAndRetry(IEnumerable<TimeSpan>, Func<Task>, CancellationToken)` | Выполняет функцию с задержками между попытками. Бросает последнее исключение, если отмена поступила во время задержки после сбоя. |

```csharp
// Экспоненциальная выдержка: 100ms → 200ms → 400ms → 800ms → 1600ms (максимум)
var strategy = Retry.Exponential(firstDelay: TimeSpan.FromMilliseconds(100), count: 5);
await Retry.WaitAndRetry(strategy, () => CallExternalApiAsync(), cancellationToken);
```

### ResetLazy\<T\>

Лениво вычисляемое перезагружаемое кэшированное значение с тремя режимами потокобезопасности.

| Свойство/Метод | Описание |
|-----------------|-------------|
| `Value` | Лениво инициализирует и возвращает кэшированное значение. |
| `IsValueCreated` | `true`, если фабрика уже была вызвана. |
| `Load()` | Принудительная инициализация (не делает ничего, если значение уже создано). |
| `Reset()` | Очищает кэш, при необходимости вызывая колбэк `valueReset` со старым значением. |

```csharp
var lazy = new ResetLazy<MyConfig>(() => ConfigLoader.Load(), valueReset: cfg => cfg.Dispose());
var config = lazy.Value;        // первое обращение запускает фабрику
lazy.Reset();                   // очищает кэш, вызывает Dispose у старого значения
config = lazy.Value;            // фабрика вызывается снова
```

### Levenshtein

Алгоритм расстояния Дамерау — Левенштейна для сравнения строк на схожесть. Оптимизирован через stackalloc для минимальных аллокаций.

| Метод | Описание |
|--------|-------------|
| `Distance(string?, string?)` | Возвращает расстояние правок (0 — точное совпадение). Безопасно для `null`. |
| `GetSimilarity(string?, string?)` | Возвращает коэффициент схожести 0.0–1.0 относительно более длинной строки. |
| `IsSimilar(string?, string?, double)` | Проверяет, что схожесть ≥ порога (по умолчанию 0.8). |

#### Levenshtein.Matcher

Нечёткое сопоставление по коллекциям (generic).

| Метод | Описание |
|--------|-------------|
| `FindMatches<T>(string?, IEnumerable<T>, Func<T, string?>, double, bool)` | Перечисляет все совпадения выше `similarityThreshold`. По умолчанию нормализует строки. |
| `FindBestMatch<T>(...)` | Возвращает лучшее одиночное совпадение (максимальная схожесть). |
| `FindBestMatch(IEnumerable<MatchResult<T>>)` | Выбирает лучшее из предварительно отфильтрованных совпадений. |
| `FindBestMatch(string?, params string?[])` | Перегрузка для массива обычных строк. Возвращает `(bestMatch, distance)`. |

```csharp
var best = Levenshtein.Matcher.FindBestMatch(
    source: "recieve",
    candidates: ["receive", "relief", "refuse"]);
// best.bestMatch == "receive", best.distance == 1

bool similar = Levenshtein.IsSimilar("hello", "hallo", threshold: 0.8);
// true
```

### MimeTypeMap

Полноценный поиск MIME-типа по расширению файла или имени файла (1000+ маппингов из Windows Registry + IANA).

| Метод | Описание |
|--------|-------------|
| `TryGetMimeType(string, out string?)` | Ищет MIME-тип по имени файла или расширению. Автоматически отбрасывает query-строки. |
| `GetMimeType(string)` | Как `TryGetMimeType`, но при отсутствии возвращает `"application/octet-stream"`. |
| `GetExtension(string, bool)` | Обратный поиск: MIME-тип → расширение. |

```csharp
string? mime;
if (MimeTypeMap.TryGetMimeType("document.pdf", out mime))
{
    Console.WriteLine(mime); // "application/pdf"
}

string ext = MimeTypeMap.GetExtension("image/png"); // ".png"
```

### ProcessExecutor / IProcessExecutor

Асинхронный исполнитель процессов с выводом в реальном времени, передачей stdin и надёжным управлением жизненным циклом.

| Метод | Описание |
|--------|-------------|
| `ExecuteAsync(ProcessStartInfo, Action<string>?, Action<string>?, TimeSpan?, CancellationToken)` | Колбэки stdout/stderr в реальном времени. |
| `ExecuteWithResultAsync(...)` | Собирает полный вывод в `ProcessExecutionResult`. |
| `ExecuteStdOutAsync(...)` | Потоково передаёт stdout в колбэк, прокачивая stdin и собирая stderr. |

#### Публичные типы

| Тип | Описание |
|------|-------------|
| `ProcessExecutionResult` | Запись: `(int ExitCode, string StandardOutput, string StandardError)` |
| `ProcessExecutionException` | Бросается при ненулевом коде выхода, свойство `Exitcode`. |
| `ProcessExecutionResultException` | Оборачивает `ProcessExecutionResult` как исключение. |
| `ProcessStartException` | Бросается, если `Process.Start()` завершился неудачей. |
| `ProcessTimeoutException` | Бросается при таймауте выполнения. |

```csharp
var result = await IProcessExecutor.Default.ExecuteWithResultAsync(new ProcessStartInfo
{
    FileName = "ffmpeg",
    Arguments = "-i input.mp4 -vn -ab 128k output.mp3",
    RedirectStandardOutput = true,
    RedirectStandardError = true
});

if (result.ExitCode != 0)
    Console.WriteLine(result.StandardError);
```
