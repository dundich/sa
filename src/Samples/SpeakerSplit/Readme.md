# SpeakerSplit

Пример .NET 10 для записи с двумя собеседниками. Входом служит MP3 или
монофонический WAV от 4 до 384 кГц. На выходе получаются `speaker-1.wav` и `speaker-2.wav`
в формате IEEE Float64 с той же частотой и числом отсчётов, что у декодированного входа. Номер спикера условный.
В обеих дорожках сохраняется время начала реплик. В паузах может быть тишина
на обеих дорожках, при наложении могут звучать обе.

[Руководство по разделению голосов](../../Libraries/Media/Sa.Media/Speakers/Readme.md)
содержит характеристики CPU, замеры памяти, расчёт места на диске,
примеры C# и контрольные интервалы разговора.
[Файлы моделей и прямые ссылки](models/Readme.md) собраны отдельно.

## Запуск из корня репозитория

Пример читает установленные веса из `src/Samples/SpeakerSplit/models/`.
Если весов ещё нет, один раз вручную выполните
`bash src/Samples/SpeakerSplit/models/download-models.sh`.
Скрипт скачивает 124,1 МиБ и сверяет SHA-256. Ему нужны Bash, curl и sha256sum.
Для программы достаточно обычного CPU. Сеть и GPU для разделения не требуются.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
    src/Tests/SpeakerSplit.Tests/data/call.mp3 src/artifacts/SpeakerSplit/demo --stats
```

Для повторного запуска укажите новый каталог вывода. Существующие WAV сохраняются.
В Git хранится только сжатый MP3 из тестовых аудиоданных.

### Настройки

```text
SpeakerSplit <input.mp3|mono.wav> [model-directory] <output-directory> [options]
```

| Флаг | Назначение |
|---|---|
| `--threads N` | Потоки на операцию ONNX Runtime. От 1 до числа доступных логических процессоров, по умолчанию до двух |
| `--cache DIR` | Приватный каталог кэша, по умолчанию выключен |
| `--stats` | Время обработки, объём управляемых аллокаций и пик памяти процесса |
| `--help` или `-h` | Справка без обработки файла |

Пример с локальными весами в другом каталоге и одним потоком ONNX.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplit -- \
    "meeting.wav" "/opt/speech/models" "out/meeting" --threads 1 --stats
```

## Регистрация в DI

В [Program.cs](Program.cs) пример читает [appsettings.json](appsettings.json)
рядом с приложением. При запуске через `dotnet run` файл копируется из проекта.
Можно задать настройки для обоих этапов.

```json
{
  "Media": {
    "FFmpeg": { "MaxConcurrentConversions": 1 },
    "Speakers": {
      "Onix": {
        "Threads": 1,
        "MaxConcurrentSeparations": 1,
        "ModelsDirectory": "src/Samples/SpeakerSplit/models",
        "CacheDirectory": null
      }
    }
  }
}
```

По умолчанию обе регистрации Speakers читают `Media:Speakers:Onix`.
Чтобы выбрать другую секцию, добавьте `.FromConfiguration("Audio:Calls")` в цепочку.
Без `IConfiguration` используйте настройки из кода и не указывайте явную секцию.

Относительные пути вычисляются от рабочего каталога. Здесь предполагается запуск
из корня репозитория. Если `ModelsDirectory` пропустить, пример найдёт `models`
в папке проекта. Явно переданные параметры CLI имеют приоритет над JSON.

Пример регистрации для приложения с `IConfiguration` в контейнере и адаптером
[CpuModel](CpuModel.cs). Для самостоятельного проекта перенесите адаптер
или замените его реализацией `ISpeakerModel`.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.FFmpeg;
using Sa.Media.Speakers;
using SpeakerSplit;

services
    .AddSaFFmpeg(b => b.FromConfiguration("Media:FFmpeg"))
    .AddSaSpeakers(b => b
        .Configure(o => o.MaxConcurrentSeparations = 1)
        .Options(o => o.Validate(x => x.Threads <= 4, "Up to four threads"))
        .UseSegmentation((_, o) => new CpuModel(o.ModelsDirectory, "segmentation", o.CacheDirectory, o.Threads))
        .UseEmbedding((_, o) => new CpuModel(o.ModelsDirectory, "embedding", o.CacheDirectory, o.Threads))
        .UseSeparation((_, o) => new CpuModel(o.ModelsDirectory, "sepformer", o.CacheDirectory, o.Threads)));
```

```csharp
public sealed class CallProcessor(TwoSpeakerSeparator separator)
{
    public Task SplitAsync(string input, string first, string second, CancellationToken ct)
        => separator.SeparateAsync(input, first, second, ct);
}
```

Для отдельного профиля замените `AddSaSpeakers` на `AddKeyedSaSpeakers("calls", b => ...)`
и используйте `[FromKeyedServices("calls")] TwoSpeakerSeparator separator`.
Ключ DI служит также именем в `IOptionsMonitor<SpeakerOptions>.Get("calls")`.
Путь секции `FromConfiguration` выбирается независимо от ключа.
Без ключа настройки доступны через `IOptions<SpeakerOptions>.Value`.

Каждый профиль создаёт singleton разделителя и по одному адаптеру на роль.
Контейнер освобождает адаптеры. Фабрики должны создавать новые экземпляры.
Настройки фиксируются при первом получении сервиса. Изменения JSON применятся
после пересоздания контейнера. `Threads` задаёт число потоков одной операции ONNX.
`MaxConcurrentSeparations` ограничивает одновременно обрабатываемые записи
на один профиль (по умолчанию одна). При значении больше единицы адаптеры
должны поддерживать параллельные вызовы.

## Устройство

Код [Sa.Media.Speakers](../../Libraries/Media/Sa.Media/Speakers) выполняет
обработку блоками. В примере [CpuModel](CpuModel.cs) связывает интерфейс
`ISpeakerModel` с нативным CPU-движком Microsoft.ML.OnnxRuntime.
В проекте-потребителе можно использовать другой движок с теми же контрактами.

1. [Pyannote segmentation 3.0](https://huggingface.co/onnx-community/pyannote-segmentation-3.0)
   размечает речь в окнах по 10 секунд с шагом 2 секунды. Решения по
   перекрывающимся окнам объединяются на сетке 10 мс.
2. [ReDimNet2 B3](https://huggingface.co/ne0xlabs/redimnet2-onnx) строит векторы
   голосов по участкам одиночной речи. Сферический k-means группирует их
   в два профиля. Номера спикеров внутри каждого окна сопоставляются с профилями.
   Для коротких неоднозначных фрагментов дополнительно сравнивается высота тона,
   если медианы голосов достаточно различаются.
3. Одиночная речь копируется из исходной волны. На наложениях
   [SepFormer Libri2Mix](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx)
   оценивает два сигнала. Масштаб и полярность подбираются методом наименьших
   квадратов. Половина остатка `x - a - b` добавляется в каждую оценку.
   Сравнение с профилями определяет порядок выходов для каждого фрагмента.
   Границы сглаживаются, значения ограничиваются диапазоном [-1, 1].

Вход и выход хранятся в double, модели работают в float32. Первые две модели
анализируют копию с частотой 16 кГц. Распознавание слов не используется.

Для каждого собеседника нужны участки одиночной речи, желательно несколько секунд.
Алгоритм предполагает ровно двух говорящих. Он может ошибаться на коротких
вставках, шуме и при похожих голосах. Если отдельных реплик недостаточно для
построения профилей, возможен InvalidDataException.

## Потоковая обработка

Файловый метод и перегрузка для потоков читают аудио окнами и пишут две дорожки
последовательно. Сначала алгоритм строит голосовые профили по всей записи,
затем уточняет границы и формирует выход. Для прямого эфира такой режим не подходит.
Если у входного потока нет перемотки, разделитель сохраняет его во временный файл.
Выходные потоки могут быть без перемотки. Все три потока остаются у вызывающего кода.
При ошибке или отмене частичный результат в переданных потоках нужно отбросить.

```csharp
await separator.SeparateAsync(inputStream, firstStream, secondStream, ct);
```

Длина записи влияет на размер разметки и набора векторов голосов.
Размер буферов аудио ограничен. Память нативных моделей учитывается отдельно.
Модель разделения загружается только при обнаружении наложения и отсутствии результата
в кэше. Для экономии памяти свой адаптер может переопределить `ISpeakerModel.RunBuffered`.
Переданный буфер действителен только во время вызова.

При частотах выше 8 кГц одиночная речь сохраняет исходную полосу. На наложениях
SepFormer разделяет сигнал в полосе до 4 кГц. Остаток, включая верхние частоты,
распределяется поровну между голосами. Каждая дорожка должна помещаться
в обычный RIFF WAV (менее 4 ГиБ).

## Тестирование

В каталоге `src/Tests/SpeakerSplit.Tests/data` хранится сжатая запись
`call.mp3`. Пример и тесты используют один и тот же `InputAudio.OpenAsync`.
Для MP3 он вызывает `Sa.Media.FFmpeg` и создаёт во временной папке
монофонический WAV IEEE Float64 с исходной частотой. При освобождении `InputAudio` папка
удаляется. Если на входе готовый WAV, он остаётся на месте.
Тесты с FFmpeg преобразуют фрагмент MP3 в PCM16, PCM24, Float32 и Float64 на
8, 16, 44,1 и 48 кГц. Для проверки форматов используются фиксированные границы реплик.
Для теста всей записи с реальными моделями задайте `SA_SPEAKER_MODELS`.
Опциональная переменная `SA_SPEAKER_CACHE` задаёт каталог кэша теста.

```bash
dotnet test --project src/Tests/SpeakerSplit.Tests
# Дополнительно прогнать полную запись с локальными моделями на одной платформе
SA_SPEAKER_MODELS="$PWD/src/Samples/SpeakerSplit/models" \
    dotnet run --project src/Tests/SpeakerSplit.Tests -f net10.0 -c Release
```

Для кэша укажите `--cache DIR`. При явном пути к моделям можно также
использовать четвёртый позиционный аргумент. При повторном запуске промежуточные
результаты будут прочитаны по контрольным суммам модели и входных данных.
Кэш содержит фрагменты аудио и признаки голосов. Удалите его после обработки.
По умолчанию программа обходится без кэша.
