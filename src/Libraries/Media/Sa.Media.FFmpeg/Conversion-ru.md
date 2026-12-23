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
await using var inputStream = File.OpenRead("input.mp3");

await IFFMpegExecutor.Default.ConvertToPcmS16LeAsync(
    inputStream,
    inputFormat: "mp3",
    onOutput: async (stream, ct) =>
    {
        // Обрабатываем WAV-поток напрямую — например, подаём в AsyncWavReader
        await using var reader = new AsyncWavReader(stream);
        await foreach (var packet in reader.ReadDoubleSamplesAsync(ct))
        {
            Console.WriteLine($"Sample: {packet.Sample:F4}");
        }
    },
    outputSampleRate: 16000,
    outputChannelCount: 1);
```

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
