# Sa.HybridFileStorage.S3

[English](Readme.md)

Провайдер S3-совместимого облачного хранилища для `Sa.HybridFileStorage`. Использует `Sa.Data.S3` клиент с автосозданием бакета, автоопределением MIME-типов и SigV4 подписью.

Начните с тестового бакета. Замените ключи доступа в примере и проверьте чтение небольшого файла после загрузки.

## Установка

```powershell
dotnet add package Sa.HybridFileStorage.S3
```

## Быстрый старт

### Регистрация

Хранилище создаёт `AddSaS3FileStorage` — публичного конструктора нет. Каждый вызов регистрирует
одно хранилище со своим именованным экземпляром опций и своим keyed bucket-клиентом:

```csharp
using Microsoft.Extensions.Hosting;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
    x.Region = "us-east-1";
})));

var host = builder.Build();

// Каждый вызов добавляет один IFileStorage; этот резолв возвращает зарегистрированный.
// Если S3-хранилищ несколько, берите GetServices<IFileStorage>() или отдайте упорядочивание
// гибридному контейнеру.
var storage = host.Services.GetRequiredService<IFileStorage>();
```

## Оглавление

- [Бакеты и параметры доступа](Registration-ru.md)
- [Запись и чтение объектов](Operations-ru.md)

## Лицензия

MIT
