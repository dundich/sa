# Регистрация и проверка параметров

[← Sa.HybridFileStorage.FileSystem](Readme-ru.md) · [English](Registration.md)

Провайдер можно подключить через `IServiceCollection` или внутри `AddSaHybridFileStorage`. Выберите один вариант регистрации для каждого экземпляра.

```csharp
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.FileSystem;

services.AddSaHybridFileStorage(h => h
    .AddSaFileSystemFileStorage("files", b => b.TempFolder(t => t.FromConfiguration("TempFolder"))));
```

## Pre-инициализация (Configure)

`Configure` выполняется первым и получает «сырые» значения:

```csharp
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder => folder.RootPath = @"C:\data\files"))));
```

## Post-инициализация (PostConfigure)

`PostConfigure` выполняется после всех `Configure` и до валидации. Регистрация уже обрезает `StorageType` / `Basket`; всё, что добавите здесь, выполнится после этого и увидит уже нормализованные значения:

```csharp
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents")
        .PostConfigure(options => options.IsReadOnly = false))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder => folder.RootPath = @"C:\data\files"))));
```

## Из конфигурации

Передайте секции через `FromConfiguration` — опции хранилища и опции temp-folder привяжутся из `IConfiguration`:

```csharp
// appsettings.json
// {
//   "FileSystemStorage": { "Basket": "documents" },
//   "TempFolder":        { "RootPath": "C:\\data\\files", "MaxAge": "30.00:00:00" }
// }

builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .FromConfiguration("FileSystemStorage")
    .TempFolder(tb => tb.FromConfiguration("TempFolder")));
```

Привязка выполняется в фиксированном слоте **до** воспроизведения действий `Options(...)`,
поэтому при одновременном использовании последнее слово остаётся за их `Configure`.

## Несколько хранилищ в одном хосте

Каждый вызов регистрирует одно хранилище под своим именем; разные имена независимы, поэтому один
хост может обслуживать несколько файловых корней. Повтор имени выбрасывает
`InvalidOperationException` — имя ключует хранилище, его именованный экземпляр опций и его
temp-folder:

```csharp
var documents = sp.GetRequiredKeyedService<IFileStorage>("documents");
var uploads   = sp.GetRequiredKeyedService<IFileStorage>("uploads");
```

Неkeyed-регистрация `IFileStorage` остаётся алиасом последнего зарегистрированного хранилища, поэтому
`sp.GetRequiredService<IFileStorage>()` продолжает работать для случая одного хранилища (и для
`IHybridFileStorage`, который перечисляет только неkeyed-регистрации).

Пустой или отсутствующий `RootPath`, либо указывающий на системную временную директорию, приводит к
`OptionsValidationException` — на старте хоста (`ValidateOnStart()`) либо на первом разрешении
контейнера, собранного вручную, — а не при первой загрузке файла.

## Справочник опций

### FileSystemStorageOptions

Один изменяемый тип, обслуживаемый конвейером options. Все свойства биндятся и устанавливаются, и
именно этот же экземпляр передаётся в хранилище — второго типа настроек и шага копирования,
который мог бы потерять свойство, больше нет. Корень хранилища и политика ввода-вывода переехали в
`TempFolderOptions` и доступны через обязательный канал `TempFolder(...)`.

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `Basket` | Имя контейнера, добавляемое к корню | `"share"` |
| `StorageType` | Префикс схемы в File ID | `"fs"` |
| `IsReadOnly` | Запрет операций записи/удаления | `false` |

`FileSystemStorageOptions.DefaultStorageType` и `FileSystemStorageOptions.DefaultBasket`
опубликованы как константы. Значения по умолчанию живут на самом типе, поэтому частичная
привязка конфигурации не затирает остальные свойства.

### TempFolderOptions (корень хранилища)

Канал `TempFolder(...)` настраивает именованный `ITempFolder`, через который хранилище читает и
пишет. Свойства, значимые для файлового хранилища:

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `RootPath` | Корневая директория хранилища; **не** должна быть пустой или совпадать с самой системной временной директорией (подпапка внутри неё допустима, но ОС может её вычистить) | `Path.GetTempPath()` (отклоняется) |
| `MaxAge` | Возраст, после которого стратегия очистки удаляет просроченную подпапку | **30 дней** (дефолт хранилища) |
| `CleanupEnabled` | Удаляет ли temp-folder хранилища просроченные подпапки вообще | `true` |
| `OverwriteFiles` | Перезаписывать ли существующий файл при записи | `true` |
| `ReadOnly` | Отклоняет любую мутацию в temp-folder. Не зависит от `FileSystemStorageOptions.IsReadOnly` — см. ниже | `false` |
| `TouchDebounce` | Задержка перед обновлением маркера активности папки после записи | 5 секунд |

`FileSystemStorageOptions.IsReadOnly` и `TempFolderOptions.ReadOnly` — два переключателя для одного
намерения: хранилище сообщает `IsReadOnly` в `HybridFileStorage` (который пропускает его при выборе
цели записи), а temp-folder обеспечивает запрет на диске. Ставьте оба, когда хранилище не должно
меняться: только флаг хранилища — гибридная цепочка его пропустит, но файлы всё равно будут
вычищаться по возрасту; только флаг temp-folder — цепочка по-прежнему выберет хранилище для записи,
и запись упадёт с `InvalidOperationException`.

`Sa.HybridFileStorage.FileSystem` поднимает `MaxAge` хранилища с дефолтных для temp-folder 24 часов
до **30 дней**, потому что файлы хранилища должны жить дольше черновой папки. Значение из секции
или из `Configure` в коде всё равно побеждает.

`CleanupEnabled = false` (тем же каналом `TempFolder(...)`) выключает удаление: хранилище работает
как обычно, но ничего не вычищается — вариант, когда временем жизни файлов управляют со стороны.
Учёт объёма и проверка свободного места продолжают работать: они только сообщают.

Валидация выполняется после post-конфигурации и проверяет:

| Требование | К чему относится |
|------------|------------------|
| `StorageType` не длиннее 10 символов, без `:`, `/` и `\` | `StorageType` |
| `Basket` 3–63 символа, начинается с буквы или `_`, без разделителя пути | `Basket` |
| `RootPath` задан и не совпадает с самой системной временной директорией | `TempFolderOptions` |

### Своя валидация

```csharp
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(options => options.Basket = "documents")
        .Validate(options => options.StorageType == "fs", "Поддерживается только схема 'fs'."))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder => folder.RootPath = @"C:\data\files"))));
```

Ваше правило выполняется в дополнение к встроенным проверкам; все ошибки собираются вместе
в итоговом `OptionsValidationException`.
