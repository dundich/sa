# Защита путей и переход с BasePath

[← Sa.HybridFileStorage.FileSystem](Readme-ru.md) · [English](Access.md)

## Обзор

Провайдер файловой системы регистрирует `IFileStorage` поверх локальной файловой системы. Файлы хранятся в корне именованного экземпляра `Sa.Data.TempFolder` по структуре:

```
{RootPath}/{Basket}/{TenantId}/{FileName}
```

Сам провайдер лишь отображает File ID в этот относительный путь и формирует результат. Корень, защита путей, маркер активности очистки и повторы при преходящих ошибках ввода-вывода — во владении temp-folder: провайдер больше не открывает `FileStream` и не вызывает `File.Delete` напрямую.

Ключевые особенности:
- **Защита путей** — каждый путь разрешается относительно корня temp-folder; обход директорий и инъекционные символы отклоняются
- **Время жизни** — файлы живут под экземпляром temp-folder с очисткой по возрасту (по умолчанию 30 дней; см. ниже)
- **Преаллокация** — temp-folder преаллоцирует целевой файл, когда длина источника известна
- **Повторы** — преходящие `IOException` / `UnauthorizedAccessException` повторяются temp-folder

## Безопасность

Провайдер защищает от обхода директорий и инъекций через защиту путей temp-folder:

1. **Санитизация путей** — ведущие символы `/` или `\` в `FileName` удаляются; разделители нормализуются, поэтому вложенное имя — это набор директорий под тенантом
2. **Контейнирование корня** — каждый разрешённый путь файла должен попадать в `{RootPath}/{Basket}` (соседний basket, лишь совпадающий по префиксу имени, этому хранилищу не принадлежит). Попытки побега через `..` отклоняются с `SecurityException`
3. **Отклонение инъекций** — `~`, shell/glob-метасимволы (`< > | & ; ` $ ^ * ? " ' %`), управляющие и невидимые Unicode-символы отклоняются с `SecurityException`
4. **Переносимые имена** — зарезервированные имена устройств Windows (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `COM0`–`COM9`, `LPT0`–`LPT9`, с расширением и без) и сегменты с точкой на конце отклоняются с `SecurityException` на любой платформе: Windows разрезолвит первое в устройство, а второе — в другой файл, так что `report.txt.` молча делил бы файл с `report.txt`
5. **Детерминированные пути** — File ID отображаются в относительные пути без вычисления, предотвращая атаки через симлинки

```csharp
// Безопасно — ведущие разделители отбрасываются, директории ниже сохраняются
new UploadFileInput { FileName = "/api/files/var/www/report.pdf" }
// Создаёт: {RootPath}/documents/1/api/files/var/www/report.pdf
// File ID: fs://documents/1/api/files/var/www/report.pdf

// Заблокировано — обнаружен обход пути
// fileName = "../../../etc/passwd" → выбрасывается SecurityException

// Заблокировано — инъекционный символ (процент из query-строки)
// fileName = "file%name.txt" → выбрасывается SecurityException
```

## Обработка ошибок

| Сценарий | Поведение |
|----------|----------|
| `IsReadOnly = true` + загрузка/удаление | Выбрасывает `HybridFileStorageWritableException` |
| `TempFolderOptions.ReadOnly = true` + загрузка/удаление | Выбрасывает `InvalidOperationException` (переключателем владеет temp-folder; ставьте и `FileSystemStorageOptions.IsReadOnly`, чтобы гибридная цепочка пропускала это хранилище) |
| Файл не найден при скачивании/удалении | Возвращает `false` (без исключения) |
| Путь указывает на директорию при скачивании/удалении | Выбрасывает `InvalidOperationException` |
| `IOException` / `UnauthorizedAccessException` при удалении | Повторяется temp-folder; возвращает `false`, если все повторы неудачны |
| Нет прав при загрузке | `UnauthorizedAccessException` из temp-folder (повторы не спасают) |
| Попытка обхода пути или инъекции | Выбрасывает `SecurityException` |
| Зарезервированное имя устройства (`NUL`, `COM1`, …) или сегмент с точкой на конце | Выбрасывает `SecurityException` |
| Испорченный или чужой File ID | `CanProcess` возвращает `false`; скачивание/удаление возвращают `false`, `GetMetadataAsync` — `null` |
| Невалидные опции | Выбрасывает `OptionsValidationException` на старте хоста (`ValidateOnStart`) или при первом разрешении |

## Миграция с `BasePath`

`FileSystemStorageOptions.BasePath` удалён: корень теперь живёт на temp-folder, за обязательным
каналом `TempFolder(...)`. Чтобы существующие File ID остались валидными, укажите в новом корне
прежнее значение:

```csharp
// Было
builder.Services.AddSaFileSystemFileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.BasePath = @"C:\data\files";
    x.Basket = "documents";
})));

// Стало
builder.Services.AddSaFileSystemFileStorage("documents", b => b
    .Options(ob => ob.Configure(x => x.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\files"))));
```

`FileSystemStorageOptions.BufferSize` тоже удалён — буфером копирования владеет temp-folder
(81920 байт). Регистрация стала только именованной: каждый существующий вызов
`AddSaFileSystemFileStorage(configure)` нуждается в имени и канале `TempFolder(...)`.
