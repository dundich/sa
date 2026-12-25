# API, типы результатов и ошибки

[← Sa.Media.FFmpeg](Readme-ru.md) · [English](Reference.md)

## Возможности

- 🎵 **Извлечение метаданных** — длительность, битрейт, формат, частота дискретизации, каналы через `ffprobe`
- 🔊 **Конвертация аудио** — PCM S16 LE WAV, PCM S32 LE WAV, сырой PCM S16 LE/F32 LE бинарник, MP3, OGG Vorbis/Opus
- 🎛️ **Манипуляция каналами** — разделение стерео на монофайлы, объединение двух моно в стерео
- 📦 **Встроенные бинарники FFmpeg** — полностью статические сборки для `win-x64` и `linux-x64`, распаковываются в каталог приложения на этапе сборки (без установки в систему и без зависимостей от системных .so)
- 💉 **Поддержка DI** — стандартная интеграция с `IServiceCollection` и конфигурацией опций
- ⚡ **Потоковый I/O** — передача аудио напрямую из потоков без промежуточных файлов

## Справочник публичного API

### IFFMpegExecutor

| Свойство/Метод | Возврат | Описание |
|----------------|---------|----------|
| `Default` | `IFFMpegExecutor` | Статический дефолтный экземпляр (использует встроенный бинарник) |
| `Executor` | `IFFRawExecutor` | Внутренний низкоуровневый процессор |
| `GetVersionAsync()` | `Task<string>` | Строка версии FFmpeg |
| `GetFormatsAsync()` | `Task<string>` | Все поддерживаемые форматы |
| `GetCodecsAsync()` | `Task<string>` | Все поддерживаемые кодеки |
| `ConvertToPcmS16LeAsync(file, file, ...)` | `Task<string>` | Конвертация в WAV-файл |
| `ConvertToPcmS16LeAsync(stream, func, ...)` | `Task` | Потоковая конвертация |
| `ConvertToPcmS16LePreservingFormatAsync(file, file, ...)` | `Task<string>` | Конвертация с сохранением формата |
| `ConvertToPcmS16LeRawAsync(file, file, ...)` | `Task<string>` | Конвертация в сырой s16le бинарный файл |
| `ConvertToPcmS16LeRawAsync(stream, func, ...)` | `Task` | Потоковая конвертация в сырой s16le |
| `ConvertToPcmS32LeAsync(file, file, ...)` | `Task<string>` | Конвертация в WAV (PCM S32 LE) |
| `ConvertToPcmF32LeAsync(file, file, ...)` | `Task<string>` | Конвертация в WAV (PCM F32 LE) |
| `ConvertToPcmF32LeRawAsync(file, file, ...)` | `Task<string>` | Конвертация в сырой f32le бинарный файл |
| `ConvertToPcmF32LeRawAsync(stream, func, ...)` | `Task` | Потоковая конвертация в сырой f32le |
| `ConvertToMp3Async(file, file, ...)` | `Task<string>` | Конвертация в MP3 |
| `ConvertToOggAsync(file, file, ...)` | `Task<string>` | Конвертация в OGG (Vorbis или Opus) |

### IFFProbeExecutor

| Свойство/Метод | Возврат | Описание |
|----------------|---------|----------|
| `Default` | `IFFProbeExecutor` | Статический дефолтный экземпляр |
| `Executor` | `IFFRawExecutor` | Внутренний низкоуровневый процессор |
| `GetChannelsAndSampleRateAsync()` | `Task<(int?, int?)>` | Сырая пара канал/частота |
| `GetMetaInfoAsync(file)` | `Task<MediaMetadata>` | Полные метаданные из пути к файлу |
| `GetMetaInfoAsync(stream, format)` | `Task<MediaMetadata>` | Полные метаданные из потока |

### IPcmS16LeChannelManipulator

| Метод | Возврат | Описание |
|-------|---------|----------|
| `SplitAsync(input, output, ...)` | `Task<IReadOnlyList<string>>` | Разбивает стерео на отдельные моно-WAV (имена: `{base}_channel_{N}.{ext}`); имя без каталога разрешается относительно `WritableDirectory`, возвращаются реально записанные пути |
| `JoinAsync(left, right, output, ...)` | `Task<string>` | Собирает два моно в стерео-WAV; разрешение выходного имени такое же, как у `SplitAsync` |

### IFFRawExecutor

| Свойство/Метод | Возврат | Описание |
|----------------|---------|----------|
| `ExecutablePath` | `string` | Путь к бинарнику ffmpeg |
| `DefaultTimeout` | `TimeSpan` | Дефолтный таймаут операции |
| `ExecuteAsync(args, ...)` | `Task<ProcessExecutionResult>` | Выполнить FFmpeg с аргументами |
| `ExecuteStdOutAsync(args, stream, func, ...)` | `Task` | Пропустить stdin/stdout через FFmpeg |

## Доменные типы

### MediaMetadata

```csharp
public sealed record MediaMetadata
{
    public double? Duration { get; init; }

    public string? FormatName { get; init; }

    public int? BitRate { get; init; }

    public long? Size { get; init; }

    public static readonly MediaMetadata Empty = new();
}
```

> `Size` — `long?` (байты): `int` переполнялся на файлах больше 2 ГБ, и ffprobe в этом случае отдавал мусор вместо размера.

### ProcessExecutionResult

```csharp
public record ProcessExecutionResult
{
    public int ExitCode { get; init; }

    public string StandardOutput { get; init; } = string.Empty;

    public string StandardError { get; init; } = string.Empty;
}
```

## Отмена и таймауты

Положительный `timeout` в `SplitAsync` задаёт общий предел для FFprobe и конвертации.
При `timeout: null` каждый исполнитель использует свой таймаут. При прямом запуске команды
`TimeSpan.Zero` и `Timeout.InfiniteTimeSpan` отключают её таймер. Недопустимая длительность
отклоняется до запуска процесса.

При отмене вызывающим кодом `OperationCanceledException.CancellationToken` совпадает с переданным
токеном. При истечении таймера библиотека выбрасывает `ProcessTimeoutException`. Самостоятельная
отмена в `onOutput` сохраняет свой токен. Подробности см. в разделе
[Владение потоками и отмена](Conversion-ru.md#владение-потоками-и-отмена).

## Исключения

| Исключение | Когда выбрасывается |
|------------|-------------------|
| `ProcessExecutionException` | Общий тип. Нулевой код выхода означает непригодный файл, ошибку JSON, отсутствие объекта формата или числа каналов при разделении |
| `ProcessExecutionResultException` | Ненулевой код выхода для файла или потока. Доступны `ExitCode`, `CommandLine` и `Result.StandardError` |
| `ProcessStartException` | Не удалось запустить процесс |
| `ProcessTimeoutException` | Истёк таймаут |
| `OperationCanceledException` | Отмена вызова или обработчика |
| `FileNotFoundException` | Отсутствует входной файл |
| `IOException` | Конфликт имён, ошибка ввода-вывода или отката |

Для раздельной обработки перехватывайте `ProcessExecutionResultException` перед базовым
`ProcessExecutionException`. В потоковом режиме stdout передаётся обработчику и в исключении
не сохраняется. Если FFprobe завершился с ошибкой и вывел некорректный JSON, приоритет имеет
ненулевой код выхода. Низкоуровневый `IFFRawExecutor.ExecuteAsync` по умолчанию возвращает код
выхода. Для получения исключений укажите `throwOnError: true`.
См. [Публикация файлов](Conversion-ru.md#публикация-файлов).
