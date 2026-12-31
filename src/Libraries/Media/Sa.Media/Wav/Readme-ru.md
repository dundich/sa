# Sa.Media · WAV

[← Sa.Media](../Readme-ru.md) · [English](Readme.md)

Асинхронное чтение WAV в .NET 10+. Публичные типы доступны в пространстве имён `Sa.Media`.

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

### Чтение блоками для распознавания

`ReadChannelAsync` заполняет переданный `Memory<float>` отсчётами одного канала.
Нумерация каналов начинается с нуля. В примере распознаватель получает по 100 мс
аудио при 16 кГц. Размер блока и частота зависят от требований модели.

```csharp
using Sa.Media;

static async Task RecognizeAsync(Stream wav, Func<ReadOnlyMemory<float>, CancellationToken, Task> accept,
    CancellationToken ct)
{
    await using var reader = AsyncWavReader.Create(wav);
    var header = await reader.GetHeaderAsync(ct);
    if (header.SampleRate != 16_000)
        throw new NotSupportedException("This recognizer expects 16 kHz audio.");

    var samples = new float[1600];
    int count;
    while ((count = await reader.ReadChannelAsync(0, samples, ct)) > 0)
        await accept(samples.AsMemory(0, count), ct);
}
```

Метод возвращает число записанных отсчётов. Последний блок может быть короче,
ноль означает конец аудио. Передавайте непустой буфер и обрабатывайте только
заполненную часть до следующего чтения. Для перекрывающихся окон можно передать
срез буфера под новые отсчёты. Частота и число каналов во входном файле не меняются.
Ридер выбирает один канал без смешивания. PCM нормализуется, значения IEEE float
не ограничиваются диапазоном ±1.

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

Все методы чтения одного ридера используют общую позицию в `data`.
Дождитесь завершения очередного чтения перед следующим вызовом.
Для независимого чтения каналов откройте отдельные ридеры.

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

- [Поддерживаемые форматы](Audio-ru.md)
- [WAV API и работа с буферами](Reference-ru.md)
