# Sa.Media

[English](Readme.md)

Асинхронный, экономичный по памяти WAV-ридер для .NET 10+. Создан для совместимости с Native AOT с нулевыми аллокациями на горячих путях. Включает конвейер подавления кросс-феда для стерео (`Sa.Media.Echo`) для разделения близко расположенных источников.

Откройте WAV и проверьте частоту дискретизации и число каналов до чтения отсчётов.

## Установка

```bash
dotnet add package Sa.Media
```

## Быстрый старт

### Чтение заголовка

```csharp
using Sa.Media;

var ct = CancellationToken.None;
await using var reader = AsyncWavReader.CreateFromFile("test.wav");

var header = await reader.GetHeaderAsync(ct);
Console.WriteLine($"{header.NumChannels}ch @ {header.SampleRate}Hz, " +
    $"{header.BitsPerSample}-bit {header.AudioFormat}, {header.GetDuration()}");
```

`Create(Stream)` оставляет поток вызывающего открытым; `CreateFromFile` владеет `FileStream` и закрывает его.

### Чтение сэмплов канала батчами

```csharp
await using var reader = AsyncWavReader.CreateFromFile("test.wav");

await foreach (AudioChunk chunk in reader.ReadChannelChunksAsync(
    channel: 0,          // с нуля
    samplesPerBatch: 4096,
    cancellationToken: ct))
{
    // chunk.Samples  — сэмплы одного канала, `samplesPerBatch * bytesPerSample` байт
    // chunk.Position — байтовое смещение первого сэмпла от начала чанка `data`
    // chunk.IsEof    — true для последнего чанка (может быть короче samplesPerBatch)
}
```

Чанки собираются целыми кадрами, поэтому `Position` всегда выровнен по кадру, а нумерация
заканчивается там, где заканчивается `data`: следующие за ним чанки как аудио не читаются.

Нумерация канала читает пайп строго последовательно: перечислять канал 0 и канал 1
одновременно на одном ридере нельзя. Если нужны оба канала — откройте файл дважды
(так и делает конвейер Echo).

### Чтение в другой кодировке

```csharp
await foreach (AudioChunk chunk in reader.ReadChannelChunksAsync(
    channel: 1,
    samplesPerBatch: 1024,
    format: AudioEncoding.Pcm24BitSigned,   // по умолчанию Pcm16BitSigned
    cancellationToken: ct))
{
    // Сырой 24-битный little-endian PCM, 3 байта на сэмпл.
}
```

`PCM16 → PCM16` — прямое копирование. Любая другая пара конвертируется через нормализованное
значение `[-1.0, 1.0]`; целочисленные форматы клампятся (NaN становится тишиной), IEEE-float
сохраняет значения за пределами ±1.0 как есть.

### Владение буфером

`AudioChunk.Samples` ссылается на **пулированный** буфер, которым владеет нумерация:

- он действителен до следующего `MoveNextAsync()` (и до завершения нумерации);
- копируйте его, если данные должны жить дольше текущей итерации;
- выход из `await foreach` возвращает буфер в пул.

### Байтовые смещения для временного диапазона

Ридер всегда читает `data` с начала и не позиционируется. `WavHeader.CalculateCutOffsets`
даёт байтовые границы `TimeRange` внутри файла, чтобы вызывающий код с собственным I/O мог
обрезать точно по границам кадров:

```csharp
WavHeader header = await reader.GetHeaderAsync(ct);

// [начало, конец) в байтах для секунд 5–15, выровнено по кадрам и ограничено
// областью аудиоданных (для потоковых записей передайте fileSize).
(long from, long to) = header.CalculateCutOffsets(TimeRange.Seconds(5, 15), fileSize);
```

## Оглавление

- [Форматы и подавление эха](Audio-ru.md)
- [WAV API и работа с буферами](Reference-ru.md)

## Лицензия

MIT

## Регистрация Echo и Speakers в DI

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo;

services.AddSaEcho(b => b
    .FromConfiguration("Media:Echo")
    .Configure(o => o.MaskFloor = 0.02)
    .Options(b => b.Validate(o => o.DominanceThresholdDb > 0, "Invalid threshold")))
    .AddKeyedSaEcho("call", b => b.FromConfiguration("Media:CallEcho"));

var echo = provider.GetRequiredKeyedService<EchoSeparator>("call");
await echo.ExecuteAsync("stereo.wav", "clean.wav", ct);
```

Для `FromConfiguration` зарегистрируйте `IConfiguration`. Настройки секции
применяются раньше `Configure`. По умолчанию используется `IOptions<EchoOptions>`,
для ключа — `IOptionsMonitor<EchoOptions>.Get("call")`. Каждый singleton фиксирует
параметры при создании. Входной и выходной пути передаются при каждом вызове.
Прямой вызов `CrossFeedSeparator.ExecuteAsync` остаётся доступен.

[Пример DI для Speakers и FFmpeg](../../../Samples/SpeakerSplit/Readme.md#регистрация-в-di)

## Два собеседника в монофоническом WAV

Для двух голосов с разной высотой тона есть [IAcousticSeparator](Speakers/Fft/Readme.md)
на C# без весов и внешних моделей. Для запуска достаточно моно WAV.
В `Sa.Media.Speakers.Fft` доступны `AddSaFft()` и `AddKeyedSaFft("phone")`.
Секция по умолчанию — `Sa:Media:Speakers:Fft`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers.Fft;

using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
var separator = provider.GetRequiredService<IAcousticSeparator>();
await separator.SeparateAsync("call.wav", "low.wav", "high.wav", ct);
```

`Sa.Media.Speakers.TwoSpeakerSeparator` обрабатывает моно WAV от 4 до 384 кГц блоками.
Вызовите `services.AddSaOnixSpeakers()` из `Sa.Media.Speakers.Onix` для локальных моделей
или передайте три реализации `ISpeakerModel` для разметки речи, сравнения голосов
и разделения наложений. [Пример SpeakerSplit](../../../Samples/SpeakerSplit/Readme.md)
содержит инструкции по загрузке моделей. CPU-адаптер и зависимость от
Microsoft.ML.OnnxRuntime входят в Sa.Media.
В [руководстве по разделению голосов](Speakers/Readme.md) приведены примеры
для файлов, потоков и массивов, параметры запуска и расчёт ресурсов.

```csharp
var separator = new Sa.Media.Speakers.TwoSpeakerSeparator(segmentation, embedding, separation);
await separator.SeparateAsync("call.wav", "first.wav", "second.wav", ct);
await separator.SeparateAsync(inputStream, firstStream, secondStream, ct);
// Для нормализованного double[] можно вызвать separator.Separate(samples, sampleRate, ct).
```

Обе дорожки имеют формат IEEE Float64 и длину исходной записи. Существующие файлы
не перезаписываются. Номера голосов условны. Для каждого нужны отдельные реплики.
Короткие вставки могут попасть на другую дорожку, а на наложениях возможны артефакты.

Потоки остаются открытыми. Для входа без перемотки используется временный файл.
Запись дорожек начинается после анализа всего разговора. В памяти хранятся
рабочие окна, векторы голосов и разметка. Выходные файлы сохраняют частоту
оригинала. На наложениях высокие частоты выше 4 кГц делятся поровну.
