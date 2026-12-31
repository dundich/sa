# Файловое хранилище и партиции

[← Быстрый старт — примеры](README-ru.md) · [English](Storage.md)

## 3. HybridFileStorage.Console

Демонстрирует `Sa.HybridFileStorage` — абстрагированный слой хранения файлов с автоматическим failover провайдера.

### Что делает

1. Регистрирует `InMemoryFileStorage` как основной провайдер.
2. Загружает текстовый файл (`"Hello, HybridFileStorage!"`).
3. Форматирует адрес через `file.ToAddressString()` и восстанавливает ссылку через `storage.File(FilePath.Parse(saved))`.
4. Скачивает и проверяет содержимое, копирует файлы и переносит папку с выводом прогресса.

### Запуск

```powershell
dotnet run --project HybridFileStorage.Console
```

### Ожидаемый вывод

```
starting
completed:Hello, HybridFileStorage!
```

## 4. Partitional.ConsoleApp

Демонстрирует декларативное партиционирование таблиц PostgreSQL с запланированными миграциями и очисткой.

### Что делает

1. Настраивает таблицу `customer`, партиционированную по списку (`country`, `city`).
2. Определяет расписание миграций для RU (Moscow, Samara), USA (Alabama, New York), FR (Paris, Lyon, Bordeaux).
3. Выполняет `partition.MigrateAsync()` для создания физических партиций.
4. Выводит список созданных партиций на следующие 3 дня.

### Запуск

```powershell
# 1. Убедитесь, что PostgreSQL запущен
docker compose up -d db

# 2. Запуск (использует захардкоженный conn string)
dotnet run --project Partitional.ConsoleApp
```

### Ожидаемый вывод

```
Hello, Partitional.PostgreSql!
list of parts:
customer_20260701
customer_RU_Moscow_20260701
...
Successfully: True
```
