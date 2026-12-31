# Модели SpeakerSplitOnnx

[← Sa.Media.Onnx](../Readme-ru.md) · [English](Readme.md) · [Авторы, первоисточники и лицензии моделей](THIRD-PARTY-NOTICES.md)

В Git хранятся инструкция, скрипт и список контрольных сумм с URL.
Три локальных файла ONNX занимают около **124,1 МиБ**. Пример работает на CPU
и не скачивает веса. Первые две модели нужны всегда, SepFormer используется
только при наложении голосов, в том числе для входа 16 кГц.

### Загрузка отдельным скриптом

Из корня репозитория запустите в Bash с установленными `curl` и `sha256sum`.

```bash
bash src/Libraries/Media/Sa.Media.Onnx/models/download-models.sh
```

Из этой папки достаточно `bash ./download-models.sh`.
[Скрипт](download-models.sh) скачивает файлы сюда, проверяет SHA-256 и
пропускает уже проверенные веса. Чтобы выбрать другой каталог, передайте
его первым аргументом. Для работы без сети перенесите три файла на целевую машину.

### Скачивание по прямым ссылкам

Сохраните файлы **под именами из первого столбца**. Ссылки на скачивание
фиксируют версию экспорта. В карточках моделей приведены сведения об авторах
и условиях использования.

| Имя файла и прямая загрузка | Карточка | Размер | Назначение |
|---|---|---:|---|
| [segmentation.onnx](https://huggingface.co/onnx-community/pyannote-segmentation-3.0/resolve/733a93b6473d019a773298e08cefa686894b1854/onnx/model.onnx) | [Pyannote 3.0](https://huggingface.co/onnx-community/pyannote-segmentation-3.0) | 5,71 МиБ | Находит речь, паузы и наложения в окнах по 10 с при 16 кГц |
| [embedding.onnx](https://huggingface.co/ne0xlabs/redimnet2-onnx/resolve/c8a3e3ac8e363aaf5e398fbb0fabe0b4973c6509/redimnet2_b3_vox2_lm_e2e.onnx) | [ReDimNet2 B3](https://huggingface.co/ne0xlabs/redimnet2-onnx) | 17,21 МиБ | Строит вектор из 192 признаков голоса из монофрагмента при 16 кГц |
| [sepformer.onnx](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx/resolve/f8c3c60de6155dbe3828717ac89db246bd792d07/sepformer.onnx) | [SepFormer Libri2Mix](https://huggingface.co/codebucketsolutions/sepformer-libri2mix-onnx) | 101,15 МиБ | Разделяет одновременно звучащие голоса на два сигнала при 8 кГц |

Для проверки из этой папки выполните `sha256sum *.onnx` и сравните значения
с [контрольными суммами](manifest.txt). Скрипт прекращает работу при несовпадении.
Проверьте существующую копию и переместите её перед повторной загрузкой. В Windows PowerShell
используйте `Get-FileHash *.onnx -Algorithm SHA256`.

### Проверка на тестовом звонке

Из корня репозитория выполните команду с новым каталогом результата.

```bash
dotnet run -c Release --project src/Samples/SpeakerSplitOnnx -- \
  src/Tests/SpeakerSplit.Tests/data/call.mp3 \
  src/artifacts/SpeakerSplitOnnx/demo --stats
```

### Отдельный тест с моделями

Обычный `dotnet test` пропускает тест `kind=live`. Для проверки всей записи
нужны FFmpeg и зависимости скрипта. Из корня репозитория запустите

```bash
dotnet run --project src/Tests/SpeakerSplit.Tests -c Release -f net10.0 -- -explicit only -trait "kind=live"
```

Тест вызывает скрипт из этой папки. При наличии всех трёх файлов с верными
SHA-256 сеть не нужна. Переменная `SA_SPEAKER_MODELS` меняет папку назначения,
`SA_SPEAKER_CACHE` задаёт необязательный кэш. Сами переменные тест не включают.

[Параметры запуска](../../../../Samples/SpeakerSplitOnnx/Readme-ru.md) ·
[Требования к CPU, памяти и диску, алгоритм и примеры C#](../Core/Readme-ru.md)
