# Бакеты и параметры доступа

[← Sa.HybridFileStorage.S3](Readme-ru.md) · [English](Registration.md)

Провайдер можно подключить через `IServiceCollection` или внутри `AddSaHybridFileStorage`. Выберите один вариант регистрации для каждого экземпляра.

```csharp
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.S3;

services.AddSaHybridFileStorage(h => h
    .AddSaS3FileStorage(b => b.FromConfiguration("S3")));
```

## Конвейер опций

`AddSaS3FileStorage` принимает стандартный колбэк опций, поэтому конфигурация идёт через
`Configure` / `PostConfigure` / `Validate` как у любого другого типа опций:

```csharp
using Sa.HybridFileStorage.S3;

builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
})));

// AddSaS3FileStorage автоматически регистрирует именованный IS3BucketClient под именем регистрации
```

Настройки транспорта здесь не вложенный объект: `TotalRequestTimeout`, `ConnectionPoolLifetime`
и `HandlerLifetime` — свойства того же экземпляра опций, из которого строится bucket-клиент.

## Из секции конфигурации

```csharp
// appsettings.json:
// { "S3FileStorage": { "Endpoint": "http://localhost:9000", "AccessKey": "…", "SecretKey": "…", "Bucket": "mybucket", "Basket": "uploads" } }
builder.Services.AddSaS3FileStorage(b => b.FromConfiguration("S3FileStorage"));
```

Секция привязывается в фиксированном слоте **первой**, поэтому `Configure` из `Options(...)`
имеет последнее слово. Действия `Options(...)` воспроизводятся после собственных `PostConfigure`
и `Validate` регистрации, так что ваши проверки дополняют встроенные, а не заменяют их.

## Справочник настроек

### S3FileStorageOptions

| Свойство | Описание | По умолчанию |
|----------|----------|-------------|
| `Endpoint` | URL S3-совместимого эндпоинта | *(обязательно)* |
| `AccessKey` | Ключ доступа | *(обязательно)* |
| `SecretKey` | Секретный ключ | *(обязательно)* |
| `Bucket` | Имя целевого бакета | *(обязательно)* |
| `Basket` | Префикс области/контейнера внутри бакета | `"share"` |
| `Region` | Регион AWS для SigV4 подписи | `"eu-central-1"` |
| `StorageType` | Префикс схемы в File ID | `"s3"` |
| `IsReadOnly` | Запрет операций записи/удаления | `false` |
| `SupportsConditionalWrites` | Поддержка If-None-Match при публикации | `false` |
| `SupportsConditionalDelete` | Поддержка If-Match при удалении | `false` |
| `TotalRequestTimeout` | Таймаут одного запроса | `180 сек` |
| `ConnectionPoolLifetime` | Время жизни пула соединений | `15 мин` |
| `HandlerLifetime` | Время жизни handler'а HttpClient | `∞` (бесконечность) |
| `Service`, `UseHttp2` | Имя сервиса для SigV4 / принудительный HTTP/2 | `"s3"` / `false` |

`S3FileStorageOptions` — один изменяемый тип, обслуживаемый конвейером опций. Настройки
подключения и транспорта он наследует от `S3BucketClientSetupOptions` — того самого типа, из
которого строится bucket-клиент. Второй копии и ручной проекции нет — именно так `UseHttp2`
раньше можно было настроить и при этом никогда не применить.

### Валидация опций

Сначала значения нормализуются (`PostConfigure`), затем проверяются. `ValidateOnStart()`
превращает неверную конфигурацию в `OptionsValidationException` на старте хоста, а не в голый
`UriFormatException` посреди первой загрузки:

| Свойство | Требование |
|----------|------------|
| `Endpoint` | абсолютный `http(s)`-URL, не пустой |
| `AccessKey`, `SecretKey`, `Bucket` | не null и не пустые |
| `StorageType` | не длиннее 10 символов, без `:`, `/` и `\` (становится схемой file ID) |
| `Basket` | 3-63 символа, начинается с буквы или `_`, без разделителя пути |
| `TotalRequestTimeout`, `ConnectionPoolLifetime` | положительные |
| `HandlerLifetime` | положительное либо `Timeout.InfiniteTimeSpan` |

Те же проверки остаются доступными и вне DI:

```csharp
options.Validate(); // бросает DataAnnotations.ValidationException с именем виновной опции
```

### Одна регистрация на коллекцию сервисов

Второй вызов `AddSaS3FileStorage` бросает `InvalidOperationException`. Провайдер владеет
безымянным экземпляром опций: второй вызов зарегистрировал бы поверх него ещё один
`IFileStorage`, и оба `Configure`-колбэка применились бы — storage молча работал бы со
слитыми настройками.

Креденшелы или целевой бакет меняются правкой единственной регистрации, а не добавлением
второй.

## Зависимости

| Пакет | Назначение |
|-------|-----------|
| `Sa.Data.S3` | S3 клиент (`IS3BucketClient`, `S3BucketClient`) |
| `Sa` | Общие утилиты (`MimeTypeMap`) |

Метод расширения `AddSaS3FileStorage` автоматически регистрирует `IS3BucketClient` под именем регистрации — через ту же внутреннюю HTTP-обвязку (пул, resilience, время жизни handler'а), которую использует публичный `AddSaS3BucketClient(name, ...)`.

## Конфликты при копировании и переносе внутри бакета

Для прямых вызовов `CopyToAsync` и `MoveToAsync` с политикой `Fail`, `Skip` или `Rename`
включите `SupportsConditionalWrites` на назначении после проверки поддержки
`If-None-Match: *` на сервере. Существующий объект сохраняется. `Fail` вызывает
`IOException`, `Skip` возвращает `Skipped = true`, а `Rename` повторяет попытку с новым именем.
Только `Overwrite` допускает замену. При переносе источник удаляется после успешного
копирования. Если после ответа 412 проверка выявляет изменение ETag источника,
операция завершается ошибкой даже с `Skip` или `Rename`.

## Условные операции Access

В настройках `S3FileStorageOptions` включайте только гарантии, проверенные для конкретного сервера.
Если сервер игнорирует заголовки, он может заменить объект или удалить изменённый источник.

```csharp
x.SupportsConditionalWrites = true;
x.SupportsConditionalDelete = true;
```

- Для обычной копии с `Write` оба флага не нужны. Встроенный клиент требует сильный ETag
  и поддержку `x-amz-copy-source-if-match` для копирования объекта и каждой части.
  Для разных бакетов на одном эндпоинте клиент назначения должен иметь доступ к источнику.
- `CreateOnly` требует на назначении `If-None-Match: *` для PUT, CopyObject и CompleteMultipartUpload.
  При отсутствии настройки запись отклоняется до передачи данных.
- Перенос требует на источнике `SupportsConditionalDelete`. После копирования выполняется
  отдельный DELETE с `If-Match` исходного ETag. Это неатомарная операция. Изменения с тем же
  ETag неразличимы. При ошибке удаления проверьте оба ключа. Подтверждённое назначение
  доступно в `exception.Data["Destination"]` как `StorageResult`.
- Свыше 5 ГиБ используются UploadPartCopy и прогресс по подтверждённым частям.
  При ошибке или отмене клиент пытается прервать незавершённую загрузку независимым запросом.
  Настройте очистку незавершённых загрузок на сервере на случай сетевого сбоя.
  Отмена уже отправленного запроса не гарантирует откат.

[Пример с FileId и лимитами](../Sa.HybridFileStorage/Registration-ru.md)
