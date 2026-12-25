# DI и выбор бинарных файлов

[← Sa.Media.FFmpeg](Readme-ru.md) · [English](Registration.md)

## С DI

`AddSaFFMpeg` подключает FFmpeg через стандартный конвейер `Microsoft.Extensions.Options` и
возвращает `IServiceCollection`, поэтому он складывается в цепочку с остальными вызовами `Add...`.
В callback `configure` передаётся `IFFMpegBuilder`: секция — через `FromConfiguration("…")`,
конвейер опций — через `Options(...)`, который получает `OptionsBuilder<FFMpegOptions>`:

```csharp
builder.Services.AddSaFFMpeg(o => o.Options(ob => ob.Configure(options =>
{
    options.ExecutablePath = @"C:\tools\ffmpeg.exe"; // опциональный override
    options.WritableDirectory = @"C:\temp\output";
    options.TimeoutSeconds = 300; // 5 минут
})));

// Использование:
var executor = serviceProvider.GetRequiredService<IFFMpegExecutor>();
var probe    = serviceProvider.GetRequiredService<IFFProbeExecutor>();
var manip    = serviceProvider.GetRequiredService<IPcmS16LeChannelManipulator>();
```

### Pre- и post-инициализация

Порядок конвейера фиксирован — **`Configure` → `PostConfigure` → валидация** — поэтому валидация
видит уже нормализованные значения. `Configure` выполняется первым и получает «сырые» значения;
`PostConfigure` выполняется после всех `Configure` и после собственной нормализации регистрации,
поэтому всё, что добавлено здесь, увидит уже нормализованное значение:

```csharp
builder.Services.AddSaFFMpeg(o => o
    .Options(ob => ob.Configure(options => options.ExecutablePath = @"C:\tools\ffmpeg.exe")
    .PostConfigure(options => options.WritableDirectory ??= Path.GetTempPath())
    .Validate(options => options.TimeoutSeconds is null or >= 5, "TimeoutSeconds должен быть не меньше 5.")));
```

Собственный `PostConfigure` регистрации приводит `ExecutablePath` и `WritableDirectory` к полным
путям, а пустое значение превращает в «не задано». Действия `Options(...)` воспроизводятся после
привязки секции и собственных проверок регистрации, поэтому их `Configure` отрабатывает
последним, а их `Validate` добавляется к встроенным проверкам, а не заменяет их.

### Привязка секции конфигурации

Передайте секцию через `FromConfiguration` — опции будут привязаны из `IConfiguration`:

```csharp
builder.Services.AddSaFFMpeg(b => b.FromConfiguration("Ffmpeg"));

// appsettings.json:
// {
//   "Ffmpeg": {
//     "ExecutablePath": "/usr/bin/ffmpeg",
//     "WritableDirectory": "/tmp/output",
//     "TimeoutSeconds": 300
//   }
// }
```

Привязка выполняется в фиксированном слоте **до** воспроизведения действий `Options(...)`,
поэтому при одновременном использовании последнее слово остаётся за их `Configure`.

### Одна регистрация на коллекцию

`AddSaFFMpeg` владеет экземпляром `FFMpegOptions` без имени, поэтому второй вызов выбрасывает
`InvalidOperationException`: две регистрации наложили бы обе `Configure` на одни и те же опции и
молча слили настройки.

## Настройки

### FFMpegOptions

| Свойство | Тип | Описание | По умолчанию |
|----------|-----|----------|-------------|
| `ExecutablePath` | `string?` | Полный путь к бинарнику ffmpeg/ffprobe | Автопоиск (встроенный → PATH) |
| `WritableDirectory` | `string?` | Каталог по умолчанию для выходных файлов без указания каталога; создаётся, если отсутствует | Не задан — имена без каталога остаются относительными к рабочему каталогу процесса |
| `TimeoutSeconds` | `int?` | Таймаут операции в секундах | `300` (5 минут) |

Хост проверяет настройки при запуске через `ValidateOnStart`. Фабрика проверяет переданные ей
`FFMpegOptions` до создания исполнителя. Допустимый диапазон `TimeoutSeconds` от 0 до 4 294 967
включительно ограничен таймером .NET. Ноль и `null` означают 300 секунд. Путь
`WritableDirectory` не должен указывать на файл. Фабрика FFmpeg создаёт отсутствующий каталог.

## Встроенные бинарники

Сборки FFmpeg упаковываются в NuGet-пакет и на этапе сборки потребителя распаковываются MSBuild-таргетом в `sa/native/` рядом с приложением. Ставить FFmpeg в систему не нужно.

**Поддерживаемые RID:** `win-x64`, `linux-x64`. **Пейлоады в пакете:** `win-x64` и `linux-x64` — оба списка намеренно совпадают. Любой другой RID (`win-arm64`, Linux arm64, macOS) не даёт пейлоада: сборка выводит заметное предупреждение, а на рантайме библиотека откатывается на системный FFmpeg (PATH или `ExecutablePath`).

### Статический пейлоад

Оба пейлоада полностью статические: у `sa/native/ffmpeg` нет динамической секции (`readelf -d`), а `ldd` отвечает *not a dynamic executable*. libav*, аудиокодеки (`libmp3lame`, `libopus`, `libvorbis`/`libvorbisenc`) и libc влинкованы внутрь, поэтому на хосте ничего ставить не нужно — пакеты `libmp3lame0`/`libopus0`/`libvorbis*` **не требуются**. Интерпретатор ELF не нужен, поэтому тот же linux-бинарник работает и на musl-дистрибутивах (RID `linux-musl-x64` сводится к пейлоаду `linux-x64`).

`build/build-linux.sh` это и обеспечивает (`--pkg-config-flags=--static` плюс `-static`) и падает, если библиотека кодека снова попала в динамические зависимости:

```bash
readelf -d sa/native/ffmpeg | grep NEEDED   # вывода быть не должно
```

⚠️ **Фолбэка с нерабочего бандла нет.** Поиск берёт первый *существующий* файл, поэтому если `sa/native/ffmpeg` есть, но не запускается, системный FFmpeg не пробуется — чините бандл или задайте `FFMpegOptions.ExecutablePath`. Причина при этом не теряется: `GetVersionAsync()`, `GetFormatsAsync()` и `GetCodecsAsync()` бросают `ProcessExecutionResultException` с кодом возврата и хвостом stderr.

**Порядок поиска:**
1. `AppContext.BaseDirectory/ffmpeg`
2. `AppContext.BaseDirectory/sa/native/ffmpeg`
3. Системный `PATH`, плюс каталоги типичных установок (`Program Files\ffmpeg\bin` на Windows; `/usr/local/bin`, `/usr/bin`, `/bin` на Unix)
