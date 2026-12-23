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

Подавление общего сигнала двух каналов на `Sa.Media`: из стереозаписи убирается то, что одинаково звучит в обоих каналах, — простой эффект «минус вокал».

### Что делает

1. Читает стерео-WAV (путь — первый аргумент).
2. Запускает `CrossFeedSeparator` с `AudioSeparationOptions`.
3. Пишет результат во временный `.wav`, печатает его размер и удаляет файл.

### Запуск

```powershell
# Из корня репозитория; без аргумента берётся
# src/Tests/Sa.MediaTests/data/pсmS16Le.wav
dotnet run --project Echo -- <path-to-stereo-wav>
```

Путь по умолчанию отсчитывается от корня репозитория, поэтому запускайте этот пример оттуда, а не из `src/Samples`.

### Ожидаемый вывод

```
Wrote suppressed output: <random>.wav
Output size: 96077 bytes
Result deleted.
```
