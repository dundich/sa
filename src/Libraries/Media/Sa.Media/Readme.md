# Sa.Media

[Русский](Readme-ru.md)

Read and process WAV audio in .NET 10 or later. Install `Sa.Media` for the three features below.

- [WAV](Wav/Readme.md) — inspect headers and read samples directly into `Memory<float>`.
- [Speakers](Speakers/Readme.md) — separate two voices in a mono recording using FFT.
- [Echo](Echo/Readme.md) — suppress cross-feed between two microphone channels in a stereo WAV.

For separation with local speech models, reference the experimental [Sa.Media.Onnx project](https://github.com/dundich/Sa/blob/main/src/Libraries/Media/Sa.Media.Onnx/Readme.md).
Only that package brings in ONNX Runtime.
