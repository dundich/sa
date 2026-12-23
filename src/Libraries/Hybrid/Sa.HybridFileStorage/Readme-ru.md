# Sa.HybridFileStorage

[English](Readme.md)

Гибридная абстракция файлового хранилища с автоматическим переключением между провайдерами. Объединяет несколько бэкендов (FileSystem, S3, PostgreSQL) под единым устойчивым API — если один провайдер становится недоступен, система переключается на другой.

## Установка

```bash
dotnet add package Sa.HybridFileStorage
```

## Проверка без внешнего хранилища

Из корня репозитория с .NET 10 SDK

```bash
dotnet run --project src/Samples/HybridFileStorage.Console
```

Пример хранит файлы в памяти процесса. Для постоянного хранения подключите провайдер из таблицы ниже.

```csharp
using Sa.HybridFileStorage;

builder.Services.AddSaHybridFileStorage(storage =>
{
    storage.ConfigureStorage((_, options) => options.AddStorage(new InMemoryFileStorage()));
});
```

Получите `IHybridFileStorage` через DI. Сохраните ID, возвращённый при загрузке, для последующего чтения. Корзина задаёт логическое место назначения и связывает его с одним или несколькими хранилищами.

## Поддерживаемые провайдеры

| Провайдер | Пакет | Регистрация | Сценарий использования |
|-----------|-------|-------------|----------------------|
| **In-Memory** | `Sa.HybridFileStorage` | `AddSaInMemoryFileStorage()` | Тестирование, эфемерные сценарии |
| **Файловая система** | `Sa.HybridFileStorage.FileSystem` | `AddSaFileSystemFileStorage(...)` | Локальная разработка, on-premise развёртывания |
| **S3-совместимое** | `Sa.HybridFileStorage.S3` | `AddSaS3FileStorage(...)` | Облачное хранилище (AWS S3, MinIO и др.) |
| **PostgreSQL** | `Sa.HybridFileStorage.Postgres` | `AddSaPostgreSqlFileStorage(...)` | Файлы внутри БД, транзакционная согласованность, партиционирование |

> Метод `Add...` каждого провайдера регистрирует `IFileStorage`, и гибридный контейнер
> автоматически подхватывает все зарегистрированные `IFileStorage`. Сами классы провайдеров
> внутренние — создавайте их через метод `Add...`, а не через `new`.

## Оглавление

- [Подключение провайдеров через DI](Registration-ru.md)
- [Маршрутизация файлов и разбор ID](Baskets-ru.md)
- [Загрузка, чтение и копирование файлов](Operations-ru.md)
- [Перехват операций и ограничение доступа](Policies-ru.md)
- [Типы результатов и ошибки](Reference-ru.md)

## Лицензия

MIT
