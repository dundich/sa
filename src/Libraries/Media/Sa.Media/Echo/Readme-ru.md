# Sa.Media.Echo

[← Sa.Media](../Readme-ru.md) · [English](Readme.md)

[IEchoSeparator](IEchoSeparator.cs) подавляет взаимные помехи двух микрофонов.
На вход подайте стерео WAV. На выходе получите один стерео WAV в PCM16
с исходной частотой дискретизации. Для моно используйте [Speakers](../Speakers/Readme-ru.md).

## Файлы и потоки

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo;

using var provider = new ServiceCollection()
    .AddSaEcho()
    .AddKeyedSaEcho("voice", o => o.Processing = EchoProcessingMode.Aggressive)
    .BuildServiceProvider();

var echo = provider.GetRequiredService<IEchoSeparator>();
await echo.SeparateAsync("recording.wav", "clean.wav", ct);

var voice = provider.GetRequiredKeyedService<IEchoSeparator>("voice");
await voice.SeparateAsync(inputStream, outputStream, ct);
```

- Передайте разные пути. Существующий выходной файл перезаписывается.
  При `outputPath: null` рядом с исходником создаётся файл с суффиксом `_linear.wav` или `_aggressive.wav`.
- Передайте два разных потока. Чтение и запись начинаются с текущих позиций.
  Потоки остаются открытыми. Для повторных проходов по входу без перемотки
  используется временный файл. Выход не требует перемотки. При ошибке отбросьте частичный результат.
- `AddSaEcho(o => o.MaskFloor = 0.02, sectionPath: "Media:Echo")` сначала читает секцию
  из зарегистрированного `IConfiguration`, затем применяет настройки из кода.
  Каждый профиль получает собственный экземпляр сервиса и фиксирует настройки при создании.

## Переход с 0.22

Вместо `CrossFeedSeparator.ExecuteAsync` внедрите `IEchoSeparator` и вызовите
`SeparateAsync`. Пути из `AudioSeparationOptions` передайте в метод, остальные
параметры задайте в [EchoOptions](EchoOptions.cs) при регистрации.
Режим обработки выбирайте через [EchoProcessingMode](EchoProcessingMode.cs).

## Подавление кросс-феда (`Sa.Media.Echo`)

Разделяет стерео-запись двух близко расположенных микрофонов на две почти независимые
дорожки. Алгоритм оценивает акустическую утечку между каналами
(`y_L = x_L + β·x_R`, `y_R = x_R + α·x_L`) и инвертирует модель.

Две стратегии:

- **Linear** — только подавление кросс-феда (быстро, мало памяти). Три реализации: в памяти,
  потоковая с точным проходом за пиком, потоковая с быстрой оценкой пика.
- **Aggressive** — подавление кросс-феда плюс спектральное маскирование по частотам для более
  резкого разделения (выше CPU и память: запись загружается целиком, до ~100 M кадров).
