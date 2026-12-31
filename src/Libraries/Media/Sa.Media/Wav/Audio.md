# WAV formats

[← WAV](Readme.md) · [Русский](Audio-ru.md)

## Features

- **Fully asynchronous** — `PipeReader`-based streaming, no blocking I/O
- **Memory efficient** — `ArrayPool` buffer reuse, one rented buffer per enumeration
- **Multi-format input** — PCM 8/16/24/32-bit, IEEE Float 32/64-bit, `WAVE_FORMAT_EXTENSIBLE`
- **Any target encoding** — `AudioEncoding.Pcm8/16/24/32`, `IeeeFloat32/64`; PCM16→PCM16 is copied straight through, everything else goes via normalized `[-1.0, 1.0]`
- **Chunk-aware** — `JUNK`, `LIST`, `bext` and any other chunk before `data` is skipped, including zero-size ones
- **Stream-safe** — a partial frame at a buffer boundary can never spin `PipeReader`; the tail is dropped
- **Streaming recordings** — `data` size `0xFFFFFFFF` is resolved from the file length when the stream is seekable

## Supported Formats

| Format | Read | Write |
|--------|------|-------|
| PCM 8-bit (unsigned) | ✅ | ✅ |
| PCM 16-bit (signed) | ✅ | ✅ |
| PCM 24-bit (signed) | ✅ | ✅ |
| PCM 32-bit (signed) | ✅ | ✅ |
| IEEE Float 32-bit | ✅ | ✅ |
| IEEE Float 64-bit | ✅ | ✅ |

Mono and stereo (up to 6 channels) are accepted. `WAVE_FORMAT_EXTENSIBLE` is read when its
`SubFormat` is PCM or IEEE float. Unknown chunks (`JUNK`, `LIST`, `bext`, …) between `fmt `
and `data` are skipped — including zero-size ones — and a missing `fmt ` chunk is reported
as `InvalidDataException` instead of being misread as data.

The Echo pipeline reads any of the formats above and always writes 16-bit PCM.
