# DI и выбор бинарных файлов

[← Sa.Media.FFmpeg](Readme-ru.md) · [English](Registration.md)

## С DI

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

Вызовите `AddSaFFmpeg` один раз для коллекции сервисов. Без параметров регистрация работает
и без `IConfiguration`. Для хоста с конфигурацией можно использовать следующий вариант.

```csharp
services.AddSaFFmpeg(b => b
    .FromConfiguration("Media:FFmpeg")
    .Configure(o => o.TimeoutSeconds = 60)
    .Options(o => o.Validate(x => x.TimeoutSeconds <= 120, "Limit exceeded")));
```

Укажите одну непустую секцию. Настройки из кода применяются после привязки независимо
от порядка вызовов. Через `Options` доступен стандартный конвейер Microsoft.Extensions.Options.
Пути нормализуются до и после обработчиков PostConfigure, заданных в билдере. Встроенные
и дополнительные проверки выполняются при запуске хоста (`ValidateOnStart`) или первом
обращении к настройкам. Ошибка проверки приводит к `OptionsValidationException`.

Сервисы регистрируются как singleton и работают со снимком настроек. Собственные реализации,
включая `IFFmpegLocator`, регистрируйте до `AddSaFFmpeg`. Внедрённый `FFmpegClient` использует
те же экземпляры, что и при прямом внедрении интерфейсов. Для объединения каналов достаточно
кодировщика. Разделение дополнительно запрашивает FFprobe.

## Без DI

```csharp
var client = FFmpegClient.Create(new FFmpegOptions
{
    ExecutablePath = "/opt/tools/ffmpeg",
    ProbeExecutablePath = "/opt/probe/ffprobe",
    WritableDirectory = "audio",
    TimeoutSeconds = 60
});
```

`Create` копирует, нормализует и проверяет настройки. При ошибке возникает `ValidationException`.
Явные пути к программам должны указывать на существующие файлы. Оставьте оба пути пустыми
для автоматического поиска. Без `ProbeExecutablePath` библиотека ищет FFprobe рядом с FFmpeg
при первом обращении. Неудачный поиск можно повторить. Каталог для записи создаётся при
получении кодировщика и применяется только к именам без каталога. Диапазон `TimeoutSeconds`
от 0 до 4 294 967. Ноль и null задают пять минут. Пустые пути игнорируются.

## Встроенные бинарники

Сборки FFmpeg упаковываются в NuGet-пакет и на этапе сборки потребителя распаковываются MSBuild-таргетом в `sa/native/` рядом с приложением. Ставить FFmpeg в систему не нужно.

**Поддерживаемые RID:** `win-x64`, `linux-x64`. **Пейлоады в пакете:** `win-x64` и `linux-x64` — оба списка намеренно совпадают. Любой другой RID (`win-arm64`, Linux arm64, macOS) не даёт пейлоада: сборка выводит заметное предупреждение, а на рантайме библиотека откатывается на системный FFmpeg (PATH или `ExecutablePath`).

### Статический пейлоад

Оба пейлоада полностью статические: у `sa/native/ffmpeg` нет динамической секции (`readelf -d`), а `ldd` отвечает *not a dynamic executable*. libav*, аудиокодеки (`libmp3lame`, `libopus`, `libvorbis`/`libvorbisenc`) и libc влинкованы внутрь, поэтому на хосте ничего ставить не нужно — пакеты `libmp3lame0`/`libopus0`/`libvorbis*` **не требуются**. Интерпретатор ELF не нужен, поэтому тот же linux-бинарник работает и на musl-дистрибутивах (RID `linux-musl-x64` сводится к пейлоаду `linux-x64`).

`build/build-linux.sh` это и обеспечивает (`--pkg-config-flags=--static` плюс `-static`) и падает, если библиотека кодека снова попала в динамические зависимости:

```bash
readelf -d sa/native/ffmpeg | grep NEEDED   # вывода быть не должно
```

Поиск останавливается на первом существующем файле. Ошибка запуска приводит к `ProcessStartException`,
ненулевой код выхода — к `ProcessExecutionResultException`. Путь можно задать через `ExecutablePath`.

**Порядок поиска:**
1. `AppContext.BaseDirectory/ffmpeg`
2. `AppContext.BaseDirectory/sa/native/ffmpeg`
3. Системный `PATH`, плюс каталоги типичных установок (`Program Files\ffmpeg\bin` на Windows; `/usr/local/bin`, `/usr/bin`, `/bin` на Unix)

## Ограничение процессов и очереди

Используйте один клиент для общей нагрузки. Сервисы одного DI-контейнера разделяют
две очереди. Каждый вызов `FFmpegClient.Create` создаёт независимые очереди.
Настройки по умолчанию

```csharp
services.AddSaFFmpeg(b => b.Configure(o =>
{
    o.MaxConcurrentConversions = 4;
    o.MaxConcurrentProbes = 8;
    o.MaxQueuedProcesses = 64;
    o.QueueTimeout = TimeSpan.FromSeconds(30);
}));
```

Оба лимита параллелизма должны быть положительными. Сверх активных команд FFmpeg и FFprobe
могут ожидать ещё по `MaxQueuedProcesses` команд. Ноль запрещает постановку в очередь.
Файловые, потоковые и Raw-вызовы используют общий лимит своего инструмента. Команда занимает
место с момента запуска до окончания работы с потоками. Split освобождает место FFprobe
до запроса места FFmpeg. В обработчике вывода избегайте ожидания вложенной команды,
которой потребуется место в той же полностью занятой очереди.

`QueueTimeout` принимает от 0 до 2 147 483 647 мс или `Timeout.InfiniteTimeSpan`.
Ноль разрешает только немедленный запуск. Бесконечное значение отключает таймер ожидания.
Ожидание можно отменить токеном. При заполненной очереди возникает `ProcessQueueFullException`,
при истечении времени ожидания — `ProcessQueueTimeoutException`. В обоих случаях процесс
не запускается, входной поток остаётся непрочитанным. Таймер процесса стартует после выхода
из очереди. Положительный `SplitOptions.Timeout` дополнительно ограничивает суммарное время
обеих очередей, обоих процессов и ожидания публикации.
