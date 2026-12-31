# Примеры разделения голосов

[← Speakers](Readme-ru.md)

## Два собеседника в монофоническом WAV

Для двух голосов с разной высотой тона есть [FFT](Fft/Readme-ru.md)
на C# без весов и внешних моделей. Для запуска достаточно моно WAV.
В `Sa.Media.Speakers.Fft` доступны `AddSaFft()` и `AddKeyedSaFft("phone")`.
Секция по умолчанию — `Sa:Media:Speakers:Fft`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;

using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "low.wav", "high.wav", ct);
```

Разделитель с моделями ONNX реализует тот же `ISpeakerSeparator` и обрабатывает моно WAV от 4 до 384 кГц блоками.
Для совместного использования с FFT задайте отдельный ключ через `AddKeyedSaOnnxSpeakers("model")`.
[Пример SpeakerSplitOnnx](../../../../Samples/SpeakerSplitOnnx/Readme-ru.md)
содержит инструкции по загрузке моделей. CPU-адаптер и зависимость от
`Microsoft.ML.OnnxRuntime` входят в экспериментальный проект [Sa.Media.Onnx](../../Sa.Media.Onnx/Readme-ru.md).

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Onnx;

using var provider = new ServiceCollection().AddSaOnnxSpeakers().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "first.wav", "second.wav", ct);
await separator.SeparateAsync(inputStream, firstStream, secondStream, ct);
```

Обе дорожки имеют формат IEEE Float64 и длину исходной записи. Существующие файлы
не перезаписываются. Номера голосов условны. Для каждого нужны отдельные реплики.
Короткие вставки могут попасть на другую дорожку, а на наложениях возможны артефакты.

Потоки остаются открытыми. Для входа без перемотки используется временный файл.
Запись дорожек начинается после анализа всего разговора. В памяти хранятся
рабочие окна, векторы голосов и разметка. Выходные файлы сохраняют частоту
оригинала. На наложениях высокие частоты выше 4 кГц делятся поровну.
