# Каналы и потоковая конвертация

[← Sa.Media.FFmpeg](Readme-ru.md) · [English](Conversion.md)

## Разделение каналов (стерео → монофайлы)

Решите через DI (класс внутренний):

```csharp
// После вызова builder.Services.AddSaFFMpeg(...):
var services = builder.Services.BuildServiceProvider();
var splitter = services.GetRequiredService<IPcmS16LeChannelManipulator>();

var resultFiles = await splitter.SplitAsync(
    inputFileName: "stereo.mp3",
    outputFileName: "output",
    outputSampleRate: 16000,
    isOverwrite: true);

// Создаёт:
//   output_channel_0.wav  — левый канал
//   output_channel_1.wav  — правый канал
```

## Объединение каналов (моно → стерео)

```csharp
var merger = services.GetRequiredService<IPcmS16LeChannelManipulator>();

var joined = await merger.JoinAsync(
    leftFileName: "left.wav",
    rightFileName: "right.wav",
    outputFileName: "stereo_output.wav",
    outputSampleRate: 16000);
```

## Потоковая конвертация (без промежуточных файлов)

```csharp
using Sa.Media;
using Sa.Media.FFmpeg;

await using var inputStream = File.OpenRead("input.mp3");
using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(1));

await IFFMpegExecutor.Default.ConvertToPcmS16LeAsync(
    inputStream,
    inputFormat: "mp3",
    onOutput: async (stream, ct) =>
    {
        await using var reader = AsyncWavReader.Create(stream);
        await foreach (var chunk in reader.ReadChannelChunksAsync(
            channel: 0, samplesPerBatch: 4096, cancellationToken: ct))
        {
            Console.WriteLine(chunk.Samples.Length);
        }
    },
    outputSampleRate: 16000,
    outputChannelCount: 1,
    cancellationToken: cancellation.Token);
```

### Владение потоками и отмена

Входной поток остаётся у вызывающего кода. Дождитесь завершения операции, прежде чем читать
его повторно или закрывать. Выходной поток доступен только внутри `onOutput`. Прочитайте его
до конца и передавайте полученный `ct` во все асинхронные операции.

Ошибка чтения источника прерывает обработку, даже если FFmpeg успел получить часть файла.
Если FFprobe завершился раньше, библиотека прекращает подачу данных и проверяет код выхода.
Ошибки обработчика передаются вызывающему коду. При отмене, таймауте или ошибке библиотека
запрашивает остановку дерева процессов и дожидается завершения операций с потоками.
Если ваш поток или обработчик игнорирует отмену, ожидание может превысить таймаут.
Уже переданные обработчику байты не откатываются.

## Сырая потоковая конвертация

```csharp
await using var inputStream = File.OpenRead("input.mp3");

await IFFMpegExecutor.Default.ConvertToPcmF32LeRawAsync(
    inputStream,
    inputFormat: "mp3",
    onOutput: async (rawStream, ct) =>
    {
        // Читаем сырой f32le бинарник — каждый float занимает 4 байта
        var buffer = new byte[4096];
        while (true)
        {
            var read = await rawStream.ReadAsync(buffer, ct);
            if (read == 0) break;
            // Обработка сырых float32 сэмплов...
        }
    },
    outputSampleRate: 48000,
    outputChannelCount: 2);
```

## Поддерживаемые конвертации

| Источник | Целевой | Метод | Примечание |
|----------|---------|-------|-----------|
| Любой, поддерживаемый FFmpeg | **PCM S16 LE WAV** | `ConvertToPcmS16LeAsync()` | Настраиваемая частота (по умолч. 16 кГц), кол-во каналов |
| Любой | **PCM S16 LE WAV** | `ConvertToPcmS16LePreservingFormatAsync()` | Сохраняет исходную частоту и каналы |
| Любой | **Сырой PCM S16 LE бинарник** | `ConvertToPcmS16LeRawAsync()` | Без WAV-заголовка, настраиваемая частота/каналы |
| Любой | **PCM S32 LE WAV** | `ConvertToPcmS32LeAsync()` | 32-bit signed integer, настраиваемая частота/каналы |
| Любой | **PCM F32 LE WAV** | `ConvertToPcmF32LeAsync()` | 32-bit IEEE float, настраиваемая частота/каналы |
| Любой | **Сырой PCM F32 LE бинарник** | `ConvertToPcmF32LeRawAsync()` | 32-bit IEEE float, без WAV-заголовка |
| Любой | **MP3** | `ConvertToMp3Async()` | 16 кГц, 128 kbps, libmp3lame |
| Любой | **OGG Vorbis** | `ConvertToOggAsync(isLibopus: false)` | Стандартный Vorbis |
| Любой | **OGG Opus** | `ConvertToOggAsync(isLibopus: true)` | Кодек Opus |

## Публикация файлов

Встроенные файловые конвертеры, `SplitAsync` и `JoinAsync` резервируют для каждого результата
уникальный временный файл в каталоге назначения. Явно указанный каталог должен существовать
и разрешать создание и переименование файлов. В Unix библиотека запрашивает доступ только
для владельца (0600). При замене файла его права могут измениться.

Перед публикацией библиотека проверяет код выхода и наличие непустого файла. Дополнительные
проверки зависят от запрошенного формата независимо от расширения имени.

| Формат | Что проверяется |
|---|---|
| WAV | Заголовок RIFF/WAVE, заявленные размеры, блок формата и непустой блок аудиоданных |
| MP3 | Признак кадра MPEG Layer III после необязательного тега ID3v2 |
| Ogg | Заголовок первой страницы, таблица сегментов и достаточный объём данных страницы |
| Сырой PCM | Целое число сэмплов по 2 байта для s16le или по 4 байта для f32le |

Полное декодирование и проверка длительности не выполняются. Потоковый обработчик может
получить данные до завершения процесса. Для атомарной публикации используйте файловый API.

При `isOverwrite: false` библиотека проверяет все пути до кодирования и отказывается заменять
файл, появившийся во время конвертации. Последняя проверка отмены происходит перед публикацией.
После неё библиотека завершает публикацию или откат.

Атомарность каждого переименования зависит от поддержки этой операции файловой системой.
При разделении стерео библиотека заранее проверяет оба канала. Между переименованиями читатель
может увидеть один новый и один старый канал. При сбое на втором файле библиотека пытается
восстановить прежний первый канал или удалить новый, если прежнего не было. При ошибке отката
`IOException` сообщает путь к резервной копии, если она есть. Удаление временных файлов
возможно только при доступности файловой системы и наличии прав. Запись из других процессов
нужно координировать отдельно. Аварийное завершение может оставить временные файлы или каналы
разных версий.
