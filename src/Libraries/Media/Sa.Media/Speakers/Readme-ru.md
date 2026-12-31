# Sa.Media.Speakers · два голоса из одной записи

[← Sa.Media](../Readme-ru.md) · [English](Readme.md)

Для FFT достаточно `Sa.Media`. Для моделей подключите экспериментальный проект [Sa.Media.Onnx](../../Sa.Media.Onnx/Readme-ru.md),
который подключает `Sa.Media` и ONNX Runtime.

Оба разделителя принимают моно WAV и формируют две синхронные дорожки Float64.
Частота дискретизации и длительность исходной записи сохраняются.

- [Разделитель с моделями ONNX](../../Sa.Media.Onnx/Core/Readme-ru.md) сопоставляет голоса по всей записи
  и применяет SepFormer на участках одновременной речи.
  [Инструкция по загрузке моделей](../../Sa.Media.Onnx/models/Readme-ru.md).
- [FFT без моделей](Fft/Readme-ru.md) использует высоту тона и спектральные признаки.
  Лучше всего работает при различимых диапазонах голосов.

## Выбор алгоритма

Оба алгоритма реализуют [ISpeakerSeparator](ISpeakerSeparator.cs). В DI можно
зарегистрировать один алгоритм без ключа и дополнительные профили с разными ключами.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;
using Sa.Media.Onnx;

using var provider = new ServiceCollection()
    .AddSaFft()
    .AddKeyedSaOnnxSpeakers("model", o => o.ModelsDirectory = "models")
    .BuildServiceProvider();

var fft = provider.GetRequiredService<ISpeakerSeparator>();
var onnx = provider.GetRequiredKeyedService<ISpeakerSeparator>("model");
```

Обе перегрузки `SeparateAsync` читают частоту дискретизации из заголовка WAV.
Можно передать три пути к файлам или три потока. Потоки остаются открытыми.
FFT выводит более низкий голос первым. При использовании моделей ONNX порядок голосов произвольный.

[Примеры для файлов и потоков](Examples-ru.md) · [Регистрация в DI](../../../../Samples/SpeakerSplitOnnx/Readme-ru.md#регистрация-в-di)

## Общий код

[SeparationIO](Shared/SeparationIO.cs) управляет файлами и потоками.
[SampleSource](Shared/SampleSource.cs) читает WAV блоками, [AnalysisSource](Shared/AnalysisSource.cs)
готовит сигнал для анализа при 8 кГц. [TrackWriter](Shared/TrackWriter.cs) записывает
дорожки на исходной частоте, а [Wave](Shared/Wave.cs) формирует заголовки WAV.
