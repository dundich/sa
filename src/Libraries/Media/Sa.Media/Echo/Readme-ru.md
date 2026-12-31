# Sa.Media.Echo

[← Sa.Media](../Readme.md) · [English](Readme.md)

## Подавление кросс-феда (`Sa.Media.Echo`)

Разделяет стерео-запись двух близко расположенных микрофонов на две почти независимые
дорожки. Алгоритм оценивает акустическую утечку между каналами
(`y_L = x_L + β·x_R`, `y_R = x_R + α·x_L`) и инвертирует модель.

Две стратегии:

- **Linear** — только подавление кросс-феда (быстро, мало памяти). Три реализации: в памяти,
  потоковая с точным проходом за пиком, потоковая с быстрой оценкой пика.
- **Aggressive** — подавление кросс-феда плюс спектральное маскирование по частотам для более
  резкого разделения (выше CPU и память: запись загружается целиком, до ~100 M кадров).

```csharp
using Sa.Media.Echo;

// Автоматический режим линейного пути: короткие записи — в памяти, длинные — потоково.
await CrossFeedSeparator.ExecuteAsync(new AudioSeparationOptions(
    InputPath: "recording.wav",
    OutputPath: "separated.wav"), CancellationToken.None);

// Aggressive со спектральным маскированием
await CrossFeedSeparator.ExecuteAsync(new AudioSeparationOptions(
    InputPath: "recording.wav",
    OutputPath: "separated_aggressive.wav",
    Processing: CrossFeedSeparator.ProcessingMode.Aggressive,
    DominanceThresholdDb: 6.0,   // порог доминирования для участков с одним источником, дБ
    SpectralMaskPower: 4.0,      // показатель степени для обострения маски
    MaskFloor: 0.01),            // минимальный уровень маски [0, 1]
    CancellationToken.None);
```

- Вход обязан быть **2-канальным (стерео)** WAV; иначе `InvalidOperationException`.
- Выход — 16-битный PCM WAV, нормализованный по пику до 0.98.
- Если `OutputPath` не задан, результат пишется рядом с входом как
  `<имя>_linear.wav` / `<имя>_aggressive.wav`.
- `OutputPath` **не может указывать на сам входной файл**: потоковые режимы создают выход
  до того, как вход дочитан, поэтому вместо урезания записи бросается `ArgumentException`.
- Линейный путь выбирает режим по размеру входа: до 32 M кадров (~12 минут при 44.1 кГц)
  обрабатываются в памяти.

## Регистрация Echo в DI

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo;

services.AddSaEcho(b => b
    .FromConfiguration("Media:Echo")
    .Configure(o => o.MaskFloor = 0.02)
    .Options(b => b.Validate(o => o.DominanceThresholdDb > 0, "Invalid threshold")))
    .AddKeyedSaEcho("call", b => b.FromConfiguration("Media:CallEcho"));

var echo = provider.GetRequiredKeyedService<EchoSeparator>("call");
await echo.ExecuteAsync("stereo.wav", "clean.wav", ct);
```

Для `FromConfiguration` зарегистрируйте `IConfiguration`. Настройки секции
применяются раньше `Configure`. По умолчанию используется `IOptions<EchoOptions>`,
для ключа — `IOptionsMonitor<EchoOptions>.Get("call")`. Каждый singleton фиксирует
параметры при создании. Входной и выходной пути передаются при каждом вызове.
Прямой вызов `CrossFeedSeparator.ExecuteAsync` остаётся доступен.

## Типы Echo (`Sa.Media.Echo`)

| Тип | Описание |
|-----|----------|
| `CrossFeedSeparator` | Конвейер подавления кросс-феда (точка входа) |
| `CrossFeedSeparator.ProcessingMode` | Enum: `Auto`, `MaximumSpeed`, `MinimumMemory`, `MinimumMemoryFastNormalize`, `Aggressive` |
| `AudioSeparationOptions` | Record: `InputPath`, `OutputPath`, `Processing`, `DominanceThresholdDb`, `SpectralMaskPower`, `MaskFloor` |
