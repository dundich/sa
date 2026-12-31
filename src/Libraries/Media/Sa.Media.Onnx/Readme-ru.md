# Sa.Media.Onnx

[English](Readme.md)

Разделяет монофоническую запись разговора на две синхронные дорожки WAV.
Модели ONNX выполняются локально на CPU. Проект подключает ONNX Runtime и
[Sa.Media](../Sa.Media/Readme-ru.md), где определён общий интерфейс `ISpeakerSeparator`.
Для чтения WAV, подавления помех Echo и разделения с помощью FFT достаточно `Sa.Media`.

## Установка и запуск

Экспериментальный проект пока не публикуется в NuGet. В каталоге приложения укажите путь к локальной копии репозитория вместо `/path/to/sa`.

```bash
dotnet add reference /path/to/sa/src/Libraries/Media/Sa.Media.Onnx/Sa.Media.Onnx.csproj
dotnet add package Microsoft.Extensions.DependencyInjection
```

Поместите файлы `segmentation.onnx`, `embedding.onnx` и `sepformer.onnx` в каталог моделей.
[Инструкция по загрузке](models/Readme-ru.md) содержит ссылки, контрольные суммы и сведения
о лицензиях. Веса распространяются отдельно. Библиотека читает их с диска и ничего не скачивает.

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

Укажите новые пути для выходных файлов или передайте три разных потока.
Обе дорожки Float64 сохраняют частоту дискретизации и длину записи.
Порядок голосов произвольный. Для каждого собеседника нужны участки, где он говорит один.

Настройки по умолчанию читаются из секции `Media:Speakers:Onnx`.
Для совместного использования с FFT зарегистрируйте `AddKeyedSaOnnxSpeakers("model")`
и `AddSaFft()` в одном контейнере.

[Алгоритм и требования к ресурсам](Core/Readme-ru.md) · [Пример SpeakerSplitOnnx](../../../Samples/SpeakerSplitOnnx/Readme-ru.md)
