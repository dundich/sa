# Sa.HybridFileStorage

[English](Readme.md)

Гибридная абстракция файлового хранилища с автоматическим переключением между провайдерами. Объединяет несколько бэкендов (FileSystem, S3, PostgreSQL) под единым устойчивым API — если один провайдер становится недоступен, система переключается на другой.

## Установка

```bash
dotnet add package Sa.HybridFileStorage
```

## Работа с файлами и папками

Получите `IHybridFileStorage` через DI. Выберите корзину, тенанта и относительный путь.
В примере используется стандартная корзина `share` провайдера InMemory.

```csharp
var docs = storage.GetBasket("share").ForTenant(42);
var file = docs.Folder("reports").File("report.pdf");
await file.UploadAsync(source, ct);
await file.DownloadAsync(destination, ct);

string saved = file.ToAddressString(); // share/42/reports/report.pdf
```

В другом запросе привяжите сохранённый [логический адрес](Baskets-ru.md) к текущему экземпляру хранилища.

```csharp
var address = FilePath.Parse(saved);
var restored = storage.File(address);
var info = await restored.GetInfoAsync(ct);
await restored.DeleteAsync(ct);
```

`FilePath.Parse` сохраняет строку целиком. Для чтения без копирования используйте
`address.BasketSpan` и `address.PathSpan`. `restored.ToAddressString()` вернёт исходный ключ.
Для асинхронных API используйте `address.PathMemory`. Hybrid передаёт `FilePath` до всех
встроенных провайдеров. При обновлении своего провайдера реализуйте
[новые методы IFileStorage](Registration-ru.md#свой-провайдер).

Путь указывает на текущий файл. При нескольких совпадениях возникает `InvalidOperationException`. Выберите конкретный ключ `FileId`.

[Примеры копирования и переноса с прогрессом](Operations-ru.md#копирование-и-перенос-с-прогрессом)

`FileBasket`, `FolderReference` и `FileReference` — неизменяемые структуры. Для повторной работы
в том же контексте используйте готовую ссылку. Между запросами передавайте `FilePath`.
[Как избежать лишних аллокаций](Baskets-ru.md#аллокации-и-сравнение).
Для одного InMemory без перехватчиков, Access, локатора и активной телеметрии
[скачивание в готовый буфер](Baskets-ru.md#скачивание-без-аллокаций) после прогрева занимает 0 Б.
Это верно и для [последовательного чтения через callback](Baskets-ru.md#чтение-через-callback-в-inmemory)
с готовым делегатом, если он завершается синхронно и сам не выделяет память.

## Проверка без внешнего хранилища

Из корня репозитория с .NET SDK 10 и 11

```bash
dotnet run --project src/Samples/HybridFileStorage.Console
```

Пример хранит файлы в памяти процесса. Для постоянного хранения подключите провайдер из таблицы ниже.

```csharp
using Sa.HybridFileStorage;

builder.Services.AddSaHybridFileStorage(h => h.AddSaInMemoryFileStorage());
```

Получите `IHybridFileStorage` через DI. Корзина задаёт логическое место назначения и связывает его с одним или несколькими хранилищами.

## Прямой доступ по FileId

Для прямой адресации получите ключ провайдера из результата загрузки или разрешите однозначный путь.

```csharp
FileId id = await file.ResolveAsync(ct);
string key = id.ToString();
await storage.DownloadToAsync(FileId.Parse(key), destination, ct);
```

## Переход на 0.23

Вместо `result.FileId` используйте `result.Id`. Для сохранения ключа провайдера вызовите
`result.Id.ToString()`, для восстановления — `FileId.Parse(key)`.
Ключи PostgreSQL теперь не содержат даты. При миграции старых ключей укажите `FileIdFormat.WithTimestamp`.
Путь на диске доступен в `LocalPath`, HTTP-адрес — в `DownloadUrl`.

По умолчанию действует `MultiTenant`. Для изоляции запросов настройте [тенантов](Registration-ru.md#тенанты) через `StrictMultiTenant` и `ITenantContext`.

В DI можно запросить только нужный контракт. Все четыре интерфейса используют один экземпляр
`IHybridFileStorage`. Методы без префикса `Try` при отсутствии файла выбрасывают `FileNotFoundException`.

| Контракт | Операции | Если файла нет |
|---|---|---|
| `IFileReader` | `DownloadAsync`, `TryDownloadAsync`, чтение в поток и память | `TryDownloadAsync` возвращает false |
| `IFileWriter` | `GetBasket`, загрузка и удаление | `TryDeleteAsync` возвращает false |
| `IFileInfoProvider` | `GetInfoAsync`, `TryGetInfoAsync`, `ExistsAsync` | null или false для проверки |
| `IFileCopier` | `CopyAsync`, `CopyToBasketAsync`, `MoveAsync`, пакетное копирование и перенос | В пакете ошибка записывается для конкретного элемента |

`Try` не скрывает отмену или сбой всех провайдеров. При отсутствии маршрута возникает
`HybridFileStorageNoAvailableException`. Низкоуровневый `IFileStorage` и перехватчики продолжают
работать со строковым ключом. Возможности конкретного провайдера доступны в `Capabilities`.
Проверка `CreateNew` происходит до открытия потока. S3 выполняет HEAD перед DELETE и требует
прав на проверку объекта.

## Поддерживаемые провайдеры

| Провайдер | Пакет | Регистрация | Сценарий использования |
|-----------|-------|-------------|----------------------|
| **In-Memory** | `Sa.HybridFileStorage` | `AddSaInMemoryFileStorage()` | Тестирование, эфемерные сценарии |
| **Файловая система** | `Sa.HybridFileStorage.FileSystem` | `AddSaFileSystemFileStorage(...)` | Локальная разработка, on-premise развёртывания |
| **S3-совместимое** | `Sa.HybridFileStorage.S3` | `AddSaS3FileStorage(...)` | Облачное хранилище (AWS S3, MinIO и др.) |
| **PostgreSQL** | `Sa.HybridFileStorage.Postgres` | `AddSaPostgreSqlFileStorage(...)` | Файлы внутри БД, транзакционная согласованность, партиционирование |

Методы из таблицы доступны и на `IServiceCollection`, и внутри `AddSaHybridFileStorage`.
Для своей реализации `IFileStorage` используйте `services.AddSaFileStorage<MyStorage>()`
или `h.AddStorage<MyStorage>()`. [Регистрация, настройки и ключи](Registration-ru.md#свой-провайдер).

Дополнительные интерфейсы из `Sa.HybridFileStorage.Providers` доступны любому провайдеру.
FileSystem, S3 и Postgres используют публичный API Hybrid. [Контракты провайдера](Registration-ru.md#контракты-провайдера).

Встроенные провайдеры работают через публичные API зависимостей. FileSystem использует
`ITempFolderTransfers`, S3 использует `IS3ObjectTransfers`, а Postgres проверяет общий пул через
`PgDataSourceResolver.SharesPool` и подключает репозиторий через `AddSaPartitionRepository`.
Доступ к внутренним типам открыт только тестовым сборкам.

## Оглавление

- [Сессии Access, права на папки и статистика](Registration-ru.md#сессии-access)
- [Подключение провайдеров через DI](Registration-ru.md)
- [Маршрутизация файлов и разбор ID](Baskets-ru.md)
- [Потоковый просмотр папок и поиск](Operations-ru.md#потоковый-просмотр-папок)
- [Загрузка, чтение и копирование файлов](Operations-ru.md)
- [Перехват операций и ограничение доступа](Policies-ru.md)
- [Типы результатов и ошибки](Reference-ru.md)

## Лицензия

MIT
