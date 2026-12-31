# FFmpeg и подавление эха

[← Быстрый старт — примеры](README-ru.md) · [English](Media.md)

## 2. FFMpeg.Console

Демонстрирует использование `Sa.Media.FFmpeg` для аудиообработки со встроенными бинарниками FFmpeg.

### Что делает

1. Получает версию FFmpeg.
2. Выводит список доступных кодеков.
3. Конвертирует `data/input.mp3` → `data/output.wav` (моно PCM_S16LE).

### Запуск

```powershell
dotnet run --project FFMpeg.Console
```

### Ожидаемый вывод

```
Hello, [Sa.Media.FFmpeg]!
ffmpeg version 6.x...
[aac, ac3, flac, ..., pcm_s16le, ...]
```

## 10. Echo

Пример получает `IEchoSeparator` из DI через `AddSaEcho()` и вызывает `SeparateAsync`.
Без аргументов он генерирует шестисекундную стереозапись с утечкой между каналами.
Можно передать путь к своему стерео WAV. Пример выводит размер результата и удаляет временные файлы.

Из корня репозитория

```bash
dotnet run --project src/Samples/Echo
dotnet run --project src/Samples/Echo -- recording.wav
```
