# AcousticSplit

Разделение двух собеседников на CPU средствами .NET 10. Пример принимает моно WAV.
Пример получает `ISpeakerSeparator` из DI через `AddSaFft()`. Для FFT достаточно пакета `Sa.Media`. ONNX Runtime не требуется.
Алгоритм Fft обходится без загрузки моделей, запуска ONNX, сети и GPU.
Для каждого голоса желательно иметь несколько секунд одиночной речи.

## Запуск из корня репозитория

```bash
dotnet run -c Release --project src/Samples/AcousticSplit -- \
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
dir=src/artifacts/AcousticSplit
mkdir -p "$dir"
ffmpeg -nostdin -n -v error -i src/Tests/SpeakerSplit.Tests/data/call.mp3 \
  -map 0:a:0 -ac 1 -c:a pcm_f64le "$dir/input.wav"
dotnet run -c Release --project src/Samples/AcousticSplit -- \
  "$dir/input.wav" "$dir/result"
```

Пример выводит время вызова в секундах, объём управляемых аллокаций и пик
резидентной памяти процесса в байтах. Распознавание слов не выполняется.
Для проверки послушайте обе дорожки с 19-й секунды, с 27-й и с 261-й.
На последнем участке голоса перекрываются, возможны слышимые остатки второго голоса.

Пример использует стандартные параметры `Sa.Media.Speakers.Fft`. Для подключения через DI см.
[Setup.cs](../../Libraries/Media/Sa.Media/Speakers/Fft/Setup.cs) и
[примеры настройки профилей, замеры и ограничения](../../Libraries/Media/Sa.Media/Speakers/Fft/Readme-ru.md).
