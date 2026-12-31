# Sa.Media.Onnx

[Русский](Readme-ru.md)

Separate a mono conversation into two time-aligned WAV tracks using local ONNX models on CPU.
The project includes the integration with ONNX Runtime and depends on
[Sa.Media](https://www.nuget.org/packages/Sa.Media) for the WAV reader and the
`ISpeakerSeparator` contract. Applications that only need FFT, Echo or WAV reading can install
`Sa.Media` alone.

## Getting started

This experimental project is not published on NuGet. From your application directory, replace `/path/to/sa` with the path to your checkout.

```bash
dotnet add reference /path/to/sa/src/Libraries/Media/Sa.Media.Onnx/Sa.Media.Onnx.csproj
dotnet add package Microsoft.Extensions.DependencyInjection
```

Place `segmentation.onnx`, `embedding.onnx` and `sepformer.onnx` in your model directory.
The [model guide](https://github.com/dundich/Sa/blob/main/src/Libraries/Media/Sa.Media.Onnx/models/Readme.md)
lists download URLs, checksums and licensing information. Model weights are distributed separately.
The library reads local files and does not download them.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Onnx;

using var provider = new ServiceCollection()
    .AddSaOnnxSpeakers(o => o.ModelsDirectory = "models")
    .BuildServiceProvider();

var separator = provider.GetRequiredService<ISpeakerSeparator>();
await separator.SeparateAsync("call.wav", "first.wav", "second.wav", CancellationToken.None);
```

Use new output paths or pass three distinct streams. The two Float64 tracks preserve the input
sample rate and length. Track order is arbitrary. Both speakers need some isolated speech.
The default configuration section is `Media:Speakers:Onnx`. To combine ONNX and FFT in one
container, use `AddKeyedSaOnnxSpeakers("model")` alongside `AddSaFft()`.

[Algorithm and resource usage](https://github.com/dundich/Sa/blob/main/src/Libraries/Media/Sa.Media.Onnx/Core/Readme.md)
· [SpeakerSplitOnnx sample](https://github.com/dundich/Sa/blob/main/src/Samples/SpeakerSplitOnnx/Readme.md)
