# Sa.Media

[English](Readme.md)

Чтение и обработка WAV в .NET 10 и новее. Для этих трёх задач достаточно пакета `Sa.Media`.

- [WAV](Wav/Readme-ru.md) — разбор заголовка и блочное чтение отсчётов прямо в `Memory<float>`.
- [Speakers](Speakers/Readme-ru.md) — разделение двух голосов в монофонической записи с помощью FFT.
- [Echo](Echo/Readme-ru.md) — подавление взаимных помех между двумя микрофонами в стереозаписи.

Для разделения голосов с локальными моделями установите [Sa.Media.Onnx](../Sa.Media.Onnx/Readme-ru.md).
Только этот пакет подключает ONNX Runtime.
