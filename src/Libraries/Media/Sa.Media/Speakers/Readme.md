# Sa.Media.Speakers · два голоса из одной записи

Оба разделителя принимают моно WAV и формируют две синхронные дорожки Float64.
Частота дискретизации и длительность исходной записи сохраняются.

- [Onix с моделями ONNX](Onix/Core/Readme.md) сопоставляет голоса по всей записи
  и применяет SepFormer на участках одновременной речи.
  [Инструкция по загрузке моделей](Onix/models/Readme.md).
- [FFT без моделей](Fft/Readme.md) использует высоту тона и спектральные признаки.
  Лучше всего работает при различимых диапазонах голосов.

## Общий код

[SeparationIO](Shared/SeparationIO.cs) управляет файлами и потоками.
[SampleSource](Shared/SampleSource.cs) читает WAV блоками, [AnalysisSource](Shared/AnalysisSource.cs)
готовит сигнал для анализа при 8 кГц. [TrackWriter](Shared/TrackWriter.cs) записывает
дорожки на исходной частоте, а [Wave](Shared/Wave.cs) формирует заголовки WAV.
