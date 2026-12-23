# WAV API и работа с буферами

[← Sa.Media](Readme-ru.md) · [English](Reference.md)

## Справочник публичного API

### Основные типы

| Тип | Описание |
|-----|----------|
| `AsyncWavReader` | Основной асинхронный ридер — создаётся из `Stream` или пути к файлу |
| `WavHeader` | Разобранный RIFF/WAV-заголовок с вычисляемыми свойствами (`IsPcm`, `IsStereo`, `GetDuration()`, …) |
| `AudioChunk` | Record: `(ReadOnlyMemory<byte> Samples, long Position, bool IsEof)` — сэмплы одного канала |
| `AudioEncoding` | Enum: PCM 8/16/24/32, IEEE Float 32/64 |
| `WaveFormatType` | Enum: `Pcm`, `Adpcm`, `IeeeFloat`, `Extensible` |
| `TimeRange` | Record: `(From, To)` с фабриками `Create`, `Ms`, `Seconds`, `RangeFromDuration`, `Default` |

### Типы Echo (`Sa.Media.Echo`)

| Тип | Описание |
|-----|----------|
| `CrossFeedSeparator` | Конвейер подавления кросс-феда (точка входа) |
| `CrossFeedSeparator.ProcessingMode` | Enum: `Auto`, `MaximumSpeed`, `MinimumMemory`, `MinimumMemoryFastNormalize`, `Aggressive` |
| `AudioSeparationOptions` | Record: `InputPath`, `OutputPath`, `Processing`, `DominanceThresholdDb`, `SpectralMaskPower`, `MaskFloor` |

### Ключевые методы `AsyncWavReader`

| Метод | Возвращает | Описание |
|-------|------------|----------|
| `Create(Stream, StreamPipeReaderOptions?)` | `AsyncWavReader` | Фабрика из потока; поток остаётся открытым (передайте `leaveOpen: false`, чтобы передать владение) |
| `CreateFromFile(string, FileStreamOptions?)` | `AsyncWavReader` | Фабрика из файла; ридер владеет `FileStream` |
| `GetHeaderAsync(ct)` | `Task<WavHeader>` | Потокобезопасный ленивый разбор заголовка; отмена первого вызова не «травит» ридер |
| `ReadChannelChunksAsync(channel, samplesPerBatch, format, ct)` | `IAsyncEnumerable<AudioChunk>` | Батчи сэмплов одного канала |
| `Dispose()` / `DisposeAsync()` | — | Идемпотентны; завершают `PipeReader` и закрывают принадлежащий файл |

### `WavHeader`

| Член | Описание |
|------|----------|
| `Validate()` | Бросает `NotSupportedException`/`InvalidDataException` для форматов и сочетаний полей, которые ридер не умеет |
| `GetDurationInSeconds(long? fileSize)` / `GetDuration()` | Длительность; для потоковых записей передайте длину файла, иначе `0` |
| `GetBytesPerSample()` / `SampleSize` | Байт на сэмпл одного канала (`BitsPerSample / 8`, `BlockAlign / NumChannels`) |
| `BlockAlign` / `GetBytesPerSecond()` | Байт на кадр / байт в секунду |
| `IsPcm`, `IsIeeeFloat`, `IsFloat`, `IsIntegerPcm`, `IsExtensible` | Формат сэмплов с учётом `SubFormat` у `WAVE_FORMAT_EXTENSIBLE` |
| `IsMono`, `IsStereo`, `NumChannels`, `SampleRate`, `BitsPerSample` | Раскладка |
| `HasDataSize`, `DataSize`, `DataOffset` | Чанк `data`; `HasDataSize == false` для потоковых записей |
| `CalculateCutOffsets(range, fileSize, alignToFrames)` | `(long cutFrom, long cutTo)` — байтовые границы `TimeRange` |
| `GetNormalizedConverter()` | `Func<ReadOnlySpan<byte>, double>` из сырого сэмпла в `[-1.0, 1.0]` |
| `ToString()` | Человекочитаемая многострочная сводка |

### Хелперы `TimeRange`

| Метод | Описание |
|-------|----------|
| `TimeRange.Create(from, to)` | Границы в `TimeSpan` |
| `TimeRange.Ms(from, to)` | Границы в миллисекундах; `long.MaxValue` — открытый конец |
| `TimeRange.Seconds(from, to)` | Границы в секундах; без `to` — открытый конец |
| `TimeRange.RangeFromDuration(from, duration)` | От начала плюс длительность |
| `TimeRange.Default` | `[0, ∞)` |
| `range.Contains(time)` | Включительное вхождение (по `TimeSpan`, `long` или `double` мс) |
| `Span<TimeRange>.Sort()` | Сортировка на месте по `From` |
| `ranges.Merge(thresholdMs)` | Слияние диапазонов, отстоящих меньше порога |
| `TimeRangeExtensions.ExpandTimeRanges(chunks, thresholdMs, gapMs)` | Слияние и растягивание соседних диапазонов с сохранением раскладки чанков |

## Примечания по производительности

- На всю нумерацию арендуется один выходной буфер (и один вспомогательный сэмпл) независимо от размера файла.
- Смещения и разбор кадров работают на `ReadOnlySequence<byte>` — без аллокаций на сэмпл и без `double`-прослойки для `PCM16 → PCM16`.
- Все внутренние await используют `ConfigureAwait(false)` — безопасно в любом контексте синхронизации.
- Ридер не позиционируется: для «обрезки» считайте смещения через `CalculateCutOffsets` и режьте в своём I/O.

## Структура проекта

```
src/Sa.Media/
├── AsyncWavReader.cs        # Ридер: заголовок, батчи по каналам
├── AudioChunk.cs            # Пулированный батч сэмплов одного канала
├── AudioEncoding.cs         # Enum целевой кодировки
├── AudioEncodingExtensions.cs
├── BinaryPipeReader.cs      # Little-endian читатель поверх PipeReader
├── PipeReaderExtensions.cs  # Хелпер пропуска байт
├── SampleConverter.cs       # PCM/float ↔ нормализованный double
├── TimeRange.cs             # Временной интервал
├── TimeRangeExtensions.cs   # Contains, Sort, Merge, ExpandTimeRanges
├── WavHeader.cs             # Модель RIFF-заголовка + смещения/длительность
├── WavHeaderReader.cs       # Разбор заголовка (с пропуском чанков)
├── WaveFormatType.cs        # Enum формата
└── WaveFormatTypeExtensions.cs

src/Sa.Media/Echo/
├── CrossFeedSeparator.cs     # Точка входа — оценка и инверсия кросс-тока
├── AudioSeparationOptions.cs # Публичные опции
├── AggressiveMode.cs         # Спектральное маскирование на STFT
├── AudioMath.cs              # Коэффициенты, перцентиль, нормализация
├── AudioConstants.cs         # Настраиваемые константы
└── WavIO.cs                  # Interleaved float I/O
```
