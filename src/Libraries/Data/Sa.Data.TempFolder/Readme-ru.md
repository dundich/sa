# Sa.Data.TempFolder

[English](Readme.md)

Управление временными каталогами: подпапки под корнем с защитой от выхода за пределы, отложенная фиксация активности записью, фоновая очистка по возрасту, сканирование объёма на пониженном приоритете с edge-событием о превышении лимита и опциональный контроль свободного места. Совместимо с Native AOT, мультиинстансальная регистрация по ключу.

Для проверки выделите отдельный каталог с правом записи. При регистрации и получении папки из DI используйте один ключ `uploads`.

## Установка

```powershell
dotnet add package Sa.Data.TempFolder
```

## Быстрый старт

```csharp
using Sa.Data.TempFolder;

builder.Services.AddSaTempFolder("uploads", b => b.Options(ob => ob.Configure(options =>
{
    options.RootPath = "/var/tmp/uploads";
    options.MaxAge = TimeSpan.FromHours(6);
    options.FolderPrefix = "up_";
})));
```

Получение — по ключу (обычный `GetRequiredService<ITempFolder>()` ключевые сервисы **не** находит):

```csharp
var temp = sp.GetRequiredKeyedService<ITempFolder>("uploads");

var jobDir = temp.CreateSubfolder("jobs/42");
var (relative, absolute) = await temp.WriteAsync(stream, "jobs/42/payload.bin", ct);
var found = await temp.ReadAsync("jobs/42/payload.bin", async (s, ct) => await s.CopyToAsync(output, ct), ct);
var removedFile = await temp.DeleteFileAsync("jobs/42/payload.bin", ct);
await foreach (var file in temp.EnumerateFilesAsync("*.part", "jobs", recursive: true, ct)) { … }
var removed = await temp.CleanupExpiredAsync(ct);
```

Колбэк `configure` получает `ITempFolderBuilder`: секция задаётся через `FromConfiguration("…")`, дефолты с низшим приоритетом — через `Defaults(…)`, а стандартные `Configure` / `PostConfigure` / `Validate` — через `Options(...)`; отдельной перегрузки с опциями нет.

## Атомарные операции с файлами

Проверьте поддержку операций у именованного `ITempFolder` через `folder is ITempFolderTransfers transfers`.
`CreateNewAsync` сохраняет существующий файл и оставляет входной поток открытым.
Проверьте совместимость реализаций через `transfers.CanTransferTo(target)`. Для операции внутри одной папки передайте её же в качестве `target`. Метод возвращает относительный и абсолютный пути в папке назначения.

```csharp
var options = new FileTransferOptions
{
    Mode = FileTransferMode.Move,
    WriteMode = FileTransferWriteMode.CreateNew,
    ExpectedSource = new FileStamp(size, lastModifiedAt)
};
var (relative, absolute) = await transfers.TransferAsync(
    "incoming/item.bin", target, "ready/item.bin", options, cancellationToken);
```

По умолчанию операция копирует файл с учётом политики перезаписи целевой папки. При запрете перезаписи конфликт вызывает `DestinationExistsException` с абсолютным путём `DestinationPath`. Перемещение требует атомарного переименования и может завершиться ошибкой между томами.

Необязательная проверка `CheckAccess` выполняется до копирования и перед финальной проверкой и публикацией, вне общей блокировки. Она может вызываться несколько раз. Для отказа выбросьте исключение. Если задан `ExpectedSource`, библиотека повторно сверяет длину и время изменения в UTC перед переименованием. Изменения содержимого с сохранением обоих значений такая проверка не обнаружит.

Копирование идёт асинхронно во временный файл рядом с целевым. До публикации его можно отменить без изменения существующего файла назначения. Сохраняются время последней записи, права Unix с учётом umask процесса и атрибуты Windows «только чтение», «скрытый», «архивный» и «системный».

Проверка доступа и атомарное переименование выполняются отдельно. Если после перемещения с перезаписью исходный путь всё ещё существует, метод выбрасывает `IOException`. Такое возможно, когда оба имени являются жёсткими ссылками на один файл. Библиотека не удаляет исходный путь повторно, поскольку другой процесс уже мог создать там новый файл.

## Оглавление

- [Корневые папки и несколько экземпляров](Registration-ru.md)
- [Место на диске и очистка папок](Cleanup-ru.md)
- [Пути и ошибки](Paths-ru.md)
