# Sa.Media.FFmpeg

[English](Readme.md)

Кроссплатформенная обёртка .NET над FFmpeg (Windows x64, Linux x64) со **встроенными полностью статическими бинарниками** — работает сразу: ни FFmpeg, ни библиотеки кодеков в систему ставить не нужно. Упрощает обработку аудио: извлечение метаданных, конвертация форматов, разделение/объединение каналов и DI-интеграция.

Для первой конвертации положите `input.mp3` в рабочий каталог. Сначала проверьте длительность исходника, затем откройте полученный WAV.

## Установка

```bash
dotnet add package Sa.Media.FFmpeg
```

## Быстрый старт

```csharp
using Sa.Media.FFmpeg;

var client = FFmpegClient.Create();
var metadata = await client.Probe.GetAudioInfoAsync("input.mp3");
Console.WriteLine($"{metadata.Duration} · {metadata.CodecName} · {metadata.SampleRate} Hz");

var result = await client.Encoder.ConvertFileAsync(
    "input.mp3", "output.wav", new AudioConversionOptions { Channels = 1 });
Console.WriteLine($"{result.OutputPath} · {result.BytesWritten} B · {result.Elapsed}");
```

Клиент можно использовать многократно. Каждый сервис создаётся при первом обращении.
Результат конвертации содержит абсолютный путь и диагностику в `StandardError`.
По умолчанию получается WAV PCM S16 LE, 16 кГц. Для сохранения исходной частоты
передайте `new AudioConversionOptions { SampleRate = null }`.

Для записи в поток используйте `ConvertFileToStreamAsync` или `ConvertStreamAsync`.
Оба принимают выходной поток или обработчик. Для атомарной записи из потока в файл
используйте `ConvertStreamToFileAsync`. [Примеры и владение потоками](Conversion-ru.md#потоковая-конвертация).

## Регистрация в DI

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.FFmpeg;

services.AddSaFFmpeg(b => b.Configure(o =>
{
    o.WritableDirectory = "audio";
    o.TimeoutSeconds = 90;
}));
```

Внедряйте `IFFmpegExecutor`, `IFFprobeExecutor`, `IPcmS16LeChannelManipulator` или `FFmpegClient`.
Клиент использует те же singleton-экземпляры. Для нескольких профилей добавьте
[клиентов с ключами](Registration-ru.md#клиенты-с-ключами) через `AddKeyedSaFFmpeg`.
У каждого профиля свои настройки и очереди.

## Проверка доступности

```csharp
var status = await client.CheckAvailabilityAsync();
Console.WriteLine($"FFmpeg {status.FFmpeg.Version} · FFprobe {status.FFprobe.Version}");
```

`status.IsAvailable` означает, что обе программы запустились и подтвердили свои версии.
Если нужна только конвертация, проверьте `status.FFmpeg.IsAvailable`. Причина сбоя доступна
в `Error` соответствующей программы. [Сроки и ошибки проверки](Registration-ru.md#проверка-доступности).

## Ограничение процессов

По умолчанию клиент запускает до 4 команд FFmpeg и 8 команд FFprobe одновременно.
В каждой очереди могут ждать до 64 команд по 30 секунд.
См. [лимиты и обработку перегрузки](Registration-ru.md#ограничение-процессов-и-очереди).
Если через две секунды после начала остановки остаются незавершённые задачи,
библиотека выдаёт предупреждение 2102.

## Целостность записи

Конвертация файлов и потоков, разделение и объединение каналов по умолчанию используют
`DecodingErrorPolicy.Strict`. Пустой результат и ошибки FFmpeg приводят к исключению,
даже если процесс вернул ноль. Для восстановления повреждённых записей явно задайте
`DecodingErrorPolicy = DecodingErrorPolicy.BestEffort`. Результат может быть неполным,
поэтому сохраняйте его отдельно. Пустой результат по-прежнему считается ошибкой.

По умолчанию `JoinAsync` дополняет короткий канал тишиной. Укажите в `ChannelOptions.LengthPolicy`
значение `ChannelLengthPolicy.RequireEqual`, чтобы отклонить каналы разной длины,
или `ChannelLengthPolicy.TrimToShortest`, чтобы оставить только общую часть.

## Отмена и таймауты

Передайте `cancellationToken` для отмены команды и `AudioConversionOptions.Timeout` для изменения таймаута по умолчанию
в пять минут. При отмене метод выбрасывает `OperationCanceledException` с исходным токеном,
при истечении времени — `ProcessTimeoutException`. Положительный таймаут `SplitAsync` охватывает
и анализ каналов, и конвертацию.

При сбое библиотека запрашивает остановку дерева процессов и дожидается завершения операций
с потоками. Оставляйте входной поток открытым до завершения вызова. Внутри `onOutput` используйте
переданный токен.

## Выходные файлы и ошибки

При конвертации, разделении и объединении каналов FFmpeg пишет во временные файлы рядом
с конечными. Библиотека проверяет результаты и атомарно переименовывает каждый файл.
Отмена или ошибка кодировщика до публикации сохраняет прежний файл. При `overwrite: false`
конфликт имён приводит к `IOException`. Стереоканалы публикуются по очереди. При сбое на втором
канале библиотека пытается восстановить первый. В произвольных командах и потоковых обработчиках
за сохранность результата отвечает вызывающий код.

Общее исключение для ошибок выполнения и проверки результата — `ProcessExecutionException`.
Подтип `ProcessExecutionResultException` содержит ненулевой код выхода и `Result.StandardError`.
При нулевом коде выхода и непригодном результате возникает `OutputValidationException`.

## Оглавление

- [Каналы и потоковая конвертация](Conversion-ru.md)
- [DI и выбор бинарных файлов](Registration-ru.md)
- [API, типы результатов и ошибки](Reference-ru.md)

## Лицензия

MIT
