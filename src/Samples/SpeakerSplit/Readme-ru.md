# SpeakerSplit

[← Примеры](../README-ru.md) · [English](Readme.md) · [С ONNX](../SpeakerSplitOnnx/Readme-ru.md)

[Исходный звонок](audio/call.mp3) · [Дорожка 1](audio/speaker-1.wav) · [Дорожка 2](audio/speaker-2.wav)

Пример разделяет два голоса в моно WAV на CPU. Он получает `ISpeakerSeparator`
через `AddSaFft()` из пакета `Sa.Media`. Модели и ONNX Runtime не нужны.
Для каждого голоса желательно иметь несколько секунд одиночной речи.

## Запуск из корня репозитория

```bash
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
  "meeting.wav" "out/meeting"
```

Первый аргумент указывает на WAV, второй задаёт каталог результата.
Программа создаст его при необходимости. При повторном запуске выберите новый каталог.
Файлы `speaker-1.wav` и `speaker-2.wav` имеют исходную частоту и одинаковую длительность.
Первая дорожка соответствует более низкому диапазону основного тона, вторая более высокому.

## Пример на тестовом разговоре

Для декодирования MP3 командой ниже требуется `ffmpeg` в `PATH`.
Разделителю достаточно полученного WAV. Файлы в `src/artifacts` исключены из Git.

```bash
dir=src/artifacts/SpeakerSplit
mkdir -p "$dir"
ffmpeg -nostdin -n -v error -i src/Samples/SpeakerSplit/audio/call.mp3 \
  -map 0:a:0 -ac 1 -c:a pcm_f64le "$dir/input.wav"
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
  "$dir/input.wav" "$dir/result"
```

Пример выводит время вызова в секундах, объём управляемых аллокаций и пик
резидентной памяти процесса в байтах. Распознавание слов не выполняется.
Для проверки послушайте обе дорожки с 19-й секунды, с 27-й и с 261-й.
На последнем участке голоса перекрываются, возможны слышимые остатки второго голоса.

Пример использует стандартные параметры `Sa.Media.Speakers.Fft`. Для подключения через DI см.
[Setup.cs](../../Libraries/Media/Sa.Media/Speakers/Fft/Setup.cs) и
[примеры настройки профилей, замеры и ограничения](../../Libraries/Media/Sa.Media/Speakers/Fft/Readme-ru.md).
