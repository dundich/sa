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

var client = new S3BucketClient(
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
services.AddSaS3BucketClient("my-client", o => o.Options(ob => ob.Configure(x =>
{
    x.Bucket = "mybucket";
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
})));
```

```csharp
IS3BucketClient client = serviceProvider.GetRequiredKeyedService<IS3BucketClient>("my-client");

await client.UploadFileAsync("docs/hello.txt", "text/plain", "hello"u8.ToArray(), ct);

// Подписанная ссылка, живёт час; null, если файла нет.
string? url = await client.GetFileUrl("docs/hello.txt", TimeSpan.FromHours(1), ct);
```

Имя регистрации — ключ всего: именованного `HttpClient`, настроек, экземпляра опций и самого клиента. Несколько клиентов на хост и правила имён — в разделе [Именованные клиенты](Clients-ru.md#именованные-клиенты).

### Список объектов с метаданными

`IS3ObjectListing` возвращает объекты и общие префиксы через ListObjectsV2. `MaxKeys`
ограничивает один ответ сервера числом от 1 до 1000. Следующая порция запрашивается
по мере чтения. Размер, `ETag` и время изменения берутся из LIST. Для типа содержимого
используйте `HeadObjectAsync`.

```csharp
if (client is IS3ObjectListing listing)
{
    var options = new S3ListOptions("docs/", Delimiter: "/", MaxKeys: 50);
    await foreach (var item in listing.ListEntriesAsync(options, ct))
        Console.WriteLine($"{item.Key} {item.IsPrefix} {item.Metadata?.Length}");
}
```

## Оглавление

- [Подключение и именованные клиенты](Clients-ru.md)

## Лицензия

MIT
