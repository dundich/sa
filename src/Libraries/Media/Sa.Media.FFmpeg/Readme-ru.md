# Sa.Media.FFmpeg

[English](Readme.md)

Кроссплатформенная обёртка .NET над FFmpeg (Windows x64, Linux x64) со **встроенными полностью статическими бинарниками** — работает сразу: ни FFmpeg, ни библиотеки кодеков в систему ставить не нужно. Упрощает обработку аудио: извлечение метаданных, конвертация форматов, разделение/объединение каналов и DI-интеграция.

Для первой конвертации положите `input.mp3` в рабочий каталог. Сначала проверьте длительность исходника, затем откройте полученный WAV.

## Установка

```bash
dotnet add package Sa.Media.FFmpeg
```

## Быстрый старт

### Дефолтные экземпляры (без настройки)

```csharp
using Sa.Media.FFmpeg;

// Извлечение метаданных
var meta = await IFFProbeExecutor.Default.GetMetaInfoAsync("input.mp3");
Console.WriteLine($"Duration: {meta.Duration}s, Format: {meta.FormatName}");

// Получение каналов и частоты отдельно
var (channels, sampleRate) = await IFFProbeExecutor.Default.GetChannelsAndSampleRateAsync("input.mp3");

// Конвертация аудио
await IFFMpegExecutor.Default.ConvertToPcmS16LeAsync(
    "input.mp3",
    "output.wav",
    outputSampleRate: 16000,
    outputChannelCount: 1);

// PCM S32 LE WAV конвертация
await IFFMpegExecutor.Default.ConvertToPcmS32LeAsync(
    "input.mp3",
    "output_s32le.wav",
    outputSampleRate: 48000,
    outputChannelCount: 2);

// Сырой float32 LE бинарник
await IFFMpegExecutor.Default.ConvertToPcmF32LeRawAsync(
    "input.mp3",
    "output_raw.f32le",
    outputSampleRate: 48000,
    outputChannelCount: 2);

// Конвертация с сохранением исходного формата
await IFFMpegExecutor.Default.ConvertToPcmS16LePreservingFormatAsync(
    "input.mp3",
    "output_preserved.wav");

// Сырой PCM S16 LE бинарник (без WAV-заголовка)
await IFFMpegExecutor.Default.ConvertToPcmS16LeRawAsync(
    "input.mp3",
    "output_raw.s16le",
    outputSampleRate: 16000,
    outputChannelCount: 1);

// Получение версии FFmpeg / форматов / кодеков
var version = await IFFMpegExecutor.Default.GetVersionAsync();
var formats = await IFFMpegExecutor.Default.GetFormatsAsync();
var codecs  = await IFFMpegExecutor.Default.GetCodecsAsync();
```

## Отмена и таймауты

Передайте `cancellationToken` для отмены команды и `timeout` для изменения таймаута по умолчанию
в пять минут. При отмене метод выбрасывает `OperationCanceledException` с исходным токеном,
при истечении времени — `ProcessTimeoutException`. Положительный таймаут `SplitAsync` охватывает
и анализ каналов, и конвертацию.

При сбое библиотека запрашивает остановку дерева процессов и дожидается завершения операций
с потоками. Оставляйте входной поток открытым до завершения вызова. Внутри `onOutput` используйте
переданный токен.

## Выходные файлы и ошибки

При конвертации, разделении и объединении каналов FFmpeg пишет во временные файлы рядом
с конечными. Библиотека проверяет результаты и атомарно переименовывает каждый файл.
Отмена или ошибка кодировщика до публикации сохраняет прежний файл. При `isOverwrite: false`
конфликт имён приводит к `IOException`. Стереоканалы публикуются по очереди. При сбое на втором
канале библиотека пытается восстановить первый. В произвольных командах и потоковых обработчиках
за сохранность результата отвечает вызывающий код.

Общее исключение для ошибок выполнения и проверки результата — `ProcessExecutionException`.
Подтип `ProcessExecutionResultException` содержит ненулевой код выхода и `Result.StandardError`.
Нулевой код в исключении означает, что результат не прошёл проверку.

## Оглавление

- [Каналы и потоковая конвертация](Conversion-ru.md)
- [DI и выбор бинарных файлов](Registration-ru.md)
- [API, типы результатов и ошибки](Reference-ru.md)

## Лицензия

MIT
