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
`TransferWithinAsync` учитывает политику перезаписи папки. Для переноса между совместимыми папками
передайте в `FileTransferGuard` размер и время изменения источника в UTC. Проверка может вызываться несколько раз.
Чтобы остановить публикацию, выбросьте исключение из проверки. Для перемещения с проверкой требуется атомарное переименование.

## Оглавление

- [Корневые папки и несколько экземпляров](Registration-ru.md)
- [Место на диске и очистка папок](Cleanup-ru.md)
- [Пути и ошибки](Paths-ru.md)
