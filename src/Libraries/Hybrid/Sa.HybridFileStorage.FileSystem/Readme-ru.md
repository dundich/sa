# Sa.HybridFileStorage.FileSystem

[English](Readme.md)

Провайдер локальной файловой системы для `Sa.HybridFileStorage`. Хранит файлы как физические файлы на диске, делегируя чтение, запись и удаление экземпляру `Sa.Data.TempFolder`, которому принадлежат корень, защита путей, маркер активности очистки и политика повторов.

Выделите каталог с правом записи. Сохраняйте ключ хранилища стабильным. Через Hybrid обращайтесь к файлам по [логическому пути](../Sa.HybridFileStorage/Baskets-ru.md).

## Установка

```powershell
dotnet add package Sa.HybridFileStorage.FileSystem
```

## Быстрый старт

Провайдер регистрируется **по имени**, потому что его корень и политика ввода-вывода живут на temp-folder, зарегистрированном под тем же именем. В callback передаётся `IFileSystemStorageBuilder`: секция опций — через `FromConfiguration("…")`, стандартные `Configure` / `PostConfigure` / `Validate` — через `Options(...)`, а **обязательный** канал корня и ввода-вывода — `TempFolder(...)`:

```csharp
using Sa.HybridFileStorage.FileSystem;

builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
    {
        folder.RootPath = @"C:\data\files";
    }))));
```

Хранилище без канала `TempFolder(...)` выбрасывает `InvalidOperationException` прямо на вызове
`AddSaFileSystemFileStorage` — файловому хранилищу без корня некуда положить файл.

Конвейер опций хранилища выполняется в фиксированном порядке — **`Configure` → `PostConfigure` → валидация**, поэтому валидация видит уже нормализованные значения.

## Оглавление

- [Регистрация и проверка параметров](Registration-ru.md)
- [Загрузка, чтение и удаление файлов](Operations-ru.md)
- [Защита путей и переход с BasePath](Access-ru.md)

## Лицензия

MIT
