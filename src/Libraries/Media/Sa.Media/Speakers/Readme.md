# Sa.Media.Speakers

[← Sa.Media](../Readme.md) · [Русский](Readme-ru.md)

For voices with distinct pitch ranges, [FFT](Fft/Readme.md)
uses C# signal processing on the CPU. It requires no trained weights or inference runtime.
Use `AddSaFft()` or `AddKeyedSaFft("phone")` from `Sa.Media.Speakers.Fft`
for configurable profiles. The default configuration section is `Sa:Media:Speakers:Fft`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;

using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "low.wav", "high.wav", ct);
```

The ONNX separator implements the same `ISpeakerSeparator` and processes mono WAV files from 4 to 384 kHz in blocks.
To use it alongside FFT, register it under a distinct key with `AddKeyedSaOnnxSpeakers("model")`.
Reference the experimental [Sa.Media.Onnx project](../../Sa.Media.Onnx/Readme.md) for ONNX Runtime support. The [SpeakerSplitOnnx sample](../../../../Samples/SpeakerSplitOnnx/Readme.md)
uses the weights listed in the [model guide](../../Sa.Media.Onnx/models/Readme.md).
The [speaker separation guide](../../Sa.Media.Onnx/Core/Readme.md)
covers model selection, CLI options, CPU and disk usage, and C# examples.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Onnx;

using var provider = new ServiceCollection().AddSaOnnxSpeakers().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "first.wav", "second.wav", ct);
await separator.SeparateAsync(inputStream, firstStream, secondStream, ct);
```

Both tracks are IEEE Float64 WAV files with the original duration. Existing files
are preserved. Speaker order is arbitrary. Each speaker needs solo speech.
Short turns may be misassigned and overlapping speech can have artifacts.

The stream overload leaves streams open and spools non-seekable input to disk.
Rendering starts after whole-call analysis. Memory includes bounded audio windows
plus voice vectors and activity labels proportional to duration. Output retains
the input sample rate. During overlap, frequencies above 4 kHz are shared equally.
