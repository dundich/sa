# Sa.Data.S3

[English](Readme.md)

Обёртка над `HttpClient` для S3-совместимых хранилищ (Minio, AWS S3, DigitalOcean Spaces и т.п.) со **своей реализацией AWS Signature Version 4** — без зависимостей от AWS SDK и Minio SDK.

Возьмите тестовый бакет с правами на запись и чтение. Замените адрес и ключи в примере. Проверьте доступ, прочитав записанный объект `docs/hello.txt`.

## Установка

```bash
dotnet add package Sa.Data.S3
```

## Быстрый старт

### Без DI

```csharp
using Sa.Data.S3;

using var client = new S3BucketClient(
    new HttpClient { Timeout = TimeSpan.FromMinutes(3) },
    new S3BucketSettings
    {
        Bucket = "mybucket",
        Endpoint = "http://localhost:9000",
        AccessKey = "ROOTUSER",
        SecretKey = "ChangeMe123"
    });

CancellationToken ct = CancellationToken.None;

await client.UploadFileAsync("docs/hello.txt", "text/plain", "hello"u8.ToArray(), ct);
// HEAD возвращает null при отсутствии ключа.
S3ObjectMetadata? headers = await client.HeadObjectAsync("docs/hello.txt", ct);
using Stream stream = await client.GetFileStreamAsync("docs/hello.txt", ct);
```

Конвейер опций подключается только с DI-регистрацией; без неё транспорт задаётся на самом `HttpClient` (таймаут, пул соединений), а HTTP/2 — `S3BucketSettings.UseHttp2`. Настройки при этом всё равно проверяются в конструкторе тем же `Validate()`, что и в конвейере: отсутствующий бакет или кривой эндпоинт падают сразу, а не посреди запроса.

### С DI

```csharp
services.AddSaS3BucketClient("my-client", b => b.Configure(x =>
{
    x.Bucket = "mybucket";
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
}));
```

Внедрите клиент по ключу через конструктор.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;

public sealed class FileService([FromKeyedServices("my-client")] IS3BucketClient client)
{
    public Task<S3ObjectMetadata?> HeadAsync(string key, CancellationToken ct)
        => client.HeadObjectAsync(key, ct);

    public IAsyncEnumerable<string> Keys(string prefix, CancellationToken ct)
        => client.ListAsync(prefix, ct);
}
```

При явном запросе из DI используйте тот же ключ.

```csharp
IS3BucketClient client = serviceProvider.GetRequiredKeyedService<IS3BucketClient>("my-client");

await client.UploadFileAsync("docs/hello.txt", "text/plain", "hello"u8.ToArray(), ct);

// Подписанная ссылка, живёт час; null, если файла нет.
string? url = await client.GetFileUrlAsync("docs/hello.txt", TimeSpan.FromHours(1), ct);
```

Имя регистрации — ключ всего: именованного `HttpClient`, настроек, экземпляра опций и самого клиента. Несколько клиентов на хост и правила имён — в разделе [Именованные клиенты](Clients-ru.md#именованные-клиенты).

### Список объектов с метаданными

`IS3ObjectListing` возвращает объекты и общие префиксы через ListObjectsV2. `MaxKeys`
ограничивает один ответ сервера числом от 1 до 1000. Следующая порция запрашивается
по мере чтения. Размер, `ETag` и время изменения берутся из LIST. Для типа содержимого
используйте `HeadObjectAsync`.

```csharp
var options = new S3ListOptions("docs/", Delimiter: "/", MaxKeys: 50);
await foreach (var item in client.ListEntriesAsync(options, ct))
    Console.WriteLine($"{item.Key} {item.IsPrefix} {item.Metadata?.Length}");
```

Для одного ключа используйте `client.HeadObjectAsync(key, ct)`, для списка ключей — `client.ListAsync(prefix, ct)`. Вызов `client.ListAsync()` перечисляет весь бакет. В коротких вызовах вроде `client.GetFileAsync(key)` токен можно опустить. Если у вызывающего кода есть токен, передайте его явно.

DI отдаёт тот же экземпляр по тому же ключу через `IS3ObjectMetadataProvider` и `IS3ObjectListing`. Для стороннего клиента без соответствующего интерфейса расширения `HeadObjectAsync` и `ListEntriesAsync` бросают `NotSupportedException`.

## Оглавление

- [Подключение и именованные клиенты](Clients-ru.md)

## Перенос объектов

Если настройками управляет другой модуль, используйте `services.AddSaS3BucketClientFromFactory("archive", sp => ...)`.
Фабрика возвращает `S3BucketClientSetupOptions`. После первого успешного вызова контейнер сохраняет настройки.
Имена клиентов должны быть уникальны для обоих способов регистрации.

По тому же ключу доступен `IS3ObjectTransfers`. Он поддерживает чтение диапазона, создание без перезаписи,
серверное копирование и условное удаление. Поток загрузки остаётся у вызывающего кода. Для удаления нужен
сильный ETag в кавычках. При копировании `S3DestinationExistsException` может означать изменение источника.
Проверьте его ETag, прежде чем считать ошибку конфликтом имён.

## Лицензия

MIT
