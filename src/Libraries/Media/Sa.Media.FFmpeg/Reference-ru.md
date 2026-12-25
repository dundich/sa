# API, типы результатов и ошибки

[← Sa.Media.FFmpeg](Readme-ru.md) · [English](Reference.md)

## Переход с 0.22

В версии 0.23 заменены прежние контракты. Обновите регистрацию, типы зависимостей и вызовы вместе.

| Прежний API | Замена |
|---|---|
| `AddSaFFMpeg`, `FFMpegOptions` | `AddSaFFmpeg`, `FFmpegOptions` |
| Статические свойства `Default` и `IFFMpegExecutorFactory` | Внедрение сервисов или один клиент `FFmpegClient.Create(options)` |
| `IFFMpegExecutor.ConvertTo…Async` | `IFFmpegExecutor.ConvertFileAsync` или `ConvertStreamAsync` с `AudioConversionOptions` |
| `IFFProbeExecutor.GetMetaInfoAsync` | `IFFprobeExecutor.GetFileMetadataAsync` или `GetStreamMetadataAsync` |
| Позиционные настройки разделения и объединения | `SplitOptions` для разделения и `ChannelOptions` для объединения |
| Свойство `Executor` | `Raw` у кодировщика и FFprobe |

## Конвертация аудио

```csharp
var client = FFmpegClient.Create();
var options = new AudioConversionOptions(AudioOutputFormat.WavF32Le)
{
    SampleRate = 48000,
    Channels = 2,
    Timeout = TimeSpan.FromSeconds(30)
};
FileConversionResult file = await client.Encoder.ConvertFileAsync("a.mp3", "a.wav", options);
var (channels, rate) = await client.Probe.GetChannelsAndSampleRateAsync(file.OutputPath);
```

Оба метода принимают одинаковые форматы. Частота и число каналов должны быть положительными
или равными null. При null соответствующий флаг FFmpeg опускается. Для файла возвращаются
`OutputPath` и `StandardError`. Передайте `overwrite: false`, чтобы запретить замену файла.
В потоковом режиме данные получает обработчик. Для проверки кодировщика доступны
`GetVersionAsync`, `GetFormatsAsync` и `GetCodecsAsync`.

| AudioOutputFormat | Контейнер | Частота по умолчанию |
|---|---|---|
| `WavS16Le`, `WavS32Le`, `WavF32Le` | WAV | 16000 Hz |
| `RawS16Le`, `RawF32Le` | PCM | 16000 Hz |
| `Mp3` | MP3, 128 kbps | 16000 Hz |
| `OggVorbis`, `OggOpus` | Ogg | null |

## Произвольные команды

```csharp
var result = await client.Probe.Raw.ExecuteAsync(
    ["-v", "error", "-show_format", "file with spaces.wav"],
    throwOnError: true);
Console.WriteLine(result.StandardOutput);
```

Передавайте в `ExecuteAsync` и `ExecuteStdOutAsync` по одному аргументу без ручных кавычек.
Готовые доверенные командные строки принимают `ExecuteCommandAsync` и `ExecuteStreamCommandAsync`.
У исполнителя есть свойства `ExecutablePath` и `DefaultTimeout`.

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

Положительный `SplitOptions.Timeout` заменяет стандартные таймауты обоих исполнителей
и задаёт один срок для анализа и конвертации. Ноль или `Timeout.InfiniteTimeSpan` отключает
оба таймера. При null каждый исполнитель использует свой таймаут. Переданный токен отмены
действует во всех режимах.

У `GetChannelsAndSampleRateAsync` перед токеном появился необязательный `TimeSpan? timeout`.
Для стандартного таймаута вызывайте `GetChannelsAndSampleRateAsync(path, cancellationToken: ct)`.
Встроенные файловые операции преобразуют локальные входные пути в абсолютные, включая имена
с начальным дефисом. В произвольных командах передаются указанные вами аргументы.

В конце stderr сохраняется до 65 536 кодовых единиц UTF-16 с учётом маркера усечения.
Ограничение действует и для одной строки без перевода строки. В потоковом режиме stdout
передаётся непосредственно обработчику.

При отмене вызывающим кодом `OperationCanceledException.CancellationToken` совпадает с переданным
токеном. При истечении таймера библиотека выбрасывает `ProcessTimeoutException`. Самостоятельная
отмена в `onOutput` сохраняет свой токен. Подробности см. в разделе
[Владение потоками и отмена](Conversion-ru.md#владение-потоками-и-отмена).

## Исключения

| Исключение | Когда выбрасывается |
|------------|-------------------|
| `ProcessExecutionException` | Общий тип. Нулевой код выхода означает непригодный файл, ошибки в строгом режиме, разную длину при `RequireEqual`, ошибку JSON, отсутствие объекта формата или числа каналов при разделении |
| `ProcessExecutionResultException` | Ненулевой код выхода для файла или потока. Доступны `ExitCode`, `CommandLine` и `Result.StandardError` |
| `ProcessStartException` | Не удалось запустить процесс |
| `ProcessQueueFullException` | Заняты все места выполнения и ожидания |
| `ProcessQueueTimeoutException` | Истекло время ожидания места в очереди запуска |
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
