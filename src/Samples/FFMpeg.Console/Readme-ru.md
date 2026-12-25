# FFMpeg.Console

**Русский** | [English](Readme.md)

Минимальное консольное приложение, демонстрирующее работу **Sa.Media.FFmpeg** — обёртки над FFmpeg со встроенными бинарниками для Windows x64 и Linux, поддерживающей конвертацию аудио, проверку кодеков и извлечение метаданных.

## Быстрый старт

```bash
# Запустите пример напрямую
dotnet run --project src/Samples/FFMpeg.Console
```

Пример конвертирует `data/input.mp3` → `data/output.wav` (PCM S16 LE, моно, 16 кГц) и выводит версии FFmpeg и FFprobe, список кодеков и параметры результата.

Доустанавливать ничего не нужно — ни на Windows x64, ни на Linux x64 (включая musl/Alpine):
встроенный FFmpeg полностью статический (`ldd sa/native/ffmpeg` → *not a dynamic executable*,
у `readelf -d` нет `NEEDED`), кодеки `libmp3lame`/`libopus`/`libvorbis` и libc влинкованы внутрь.

> Для явного выбора программы задайте `FFmpegOptions.ExecutablePath`.
> Ошибка запуска приводит к `ProcessStartException`, ненулевой код выхода — к `ProcessExecutionResultException`.

> **Почему `ProjectReference`, а не `PackageReference`.** Сэмпл намеренно ссылается на
> `Sa.Media.FFmpeg.csproj`. Локальный фид `src/nupkgs` в git пустой, а `packageSourceMapping`
> в `nuget.config` разрешает `Sa.*` только из него, поэтому `PackageReference` ломает
> `dotnet restore src/Sa.slnx` на чистом клоне (NU1101). Путь упакованного пакета
> (`buildTransitive/Sa.Media.FFmpeg.targets`) проверяет `./build-sh/do-package-check.sh` в CI.

---

## Код примера

```csharp
using Sa.Media.FFmpeg;

Console.WriteLine("Hello, [Sa.Media.FFmpeg]!");
var client = FFmpegClient.Create();
var status = await client.CheckAvailabilityAsync();
if (!status.IsAvailable)
{
    Console.Error.WriteLine(status.FFmpeg.Error ?? status.FFprobe.Error);
    Environment.ExitCode = 1;
    return;
}
Console.WriteLine($"FFmpeg {status.FFmpeg.Version} · FFprobe {status.FFprobe.Version}");
var ffmpeg = client.Encoder;
var codecs = await ffmpeg.GetCodecsAsync();
Console.WriteLine(codecs);

// data\ рядом с приложением (CopyToOutputDirectory), а не относительно текущего каталога:
// `dotnet run --project Samples/FFMpeg.Console` из src\ иначе искал бы src\data\input.mp3.
var dataDir = Path.Combine(AppContext.BaseDirectory, "data");

// У демонстрационного MP3 повреждены кадры. Явно включаем восстановление звука.
var result = await ffmpeg.ConvertFileAsync(
    Path.Combine(dataDir, "input.mp3"),
    Path.Combine(dataDir, "output.wav"),
    new AudioConversionOptions { Channels = 1, DecodingErrorPolicy = DecodingErrorPolicy.BestEffort });
Console.WriteLine($"{result.OutputPath} · {result.BytesWritten} B · {result.Elapsed}");
var info = await client.Probe.GetAudioInfoAsync(result.OutputPath);
Console.WriteLine($"{info.CodecName} · {info.Channels} ch · {info.SampleRate} Hz · {info.Duration}");
```

## Использование с DI

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.FFmpeg;

services.AddSaFFmpeg(b => b.Configure(o =>
{
    o.WritableDirectory = "audio";
    o.TimeoutSeconds = 90;
}));
```

```csharp
public sealed class AudioService(IFFmpegExecutor encoder)
{
    public Task<FileConversionResult> EncodeAsync(string source, CancellationToken ct)
        => encoder.ConvertFileAsync(source, "output.ogg",
            new AudioConversionOptions(AudioOutputFormat.OggOpus),
            overwrite: false, cancellationToken: ct);
}
```

## Файлы Проекта

| Файл | Путь |
|------|------|
| Исходный код | `src/Samples/FFMpeg.Console/Program.cs` |
| Проектный файл | `src/Samples/FFMpeg.Console/FFMpeg.Console.csproj` |
| Входной тестовый файл | `src/Samples/FFMpeg.Console/data/input.mp3` |

---

## Лицензия

MIT
