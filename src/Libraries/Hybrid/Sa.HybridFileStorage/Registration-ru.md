# Подключение провайдеров через DI

[← Sa.HybridFileStorage](Readme-ru.md) · [English](Registration.md)

## Быстрый старт

### Регистрация (Generic Host)

Публичного конструктора «без DI» нет: гибридное хранилище создаёт
`AddSaHybridFileStorage`, и в цепочку failover попадает каждый `IFileStorage`,
зарегистрированный до этого вызова, — в порядке регистрации.

```csharp
using Microsoft.Extensions.Hosting;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;
using Sa.HybridFileStorage.S3;
using System.Text;

var builder = Host.CreateApplicationBuilder(args);

// 1. Провайдеры регистрируют себя сами. Каждый вызов добавляет IFileStorage — а для файловой
//    системы ещё и собственный keyed temp folder. Несколько провайдеров (и корзин) уживаются.
builder.Services
    .AddSaInMemoryFileStorage()
    .AddSaFileSystemFileStorage("files", b => b
        .Options(ob => ob.Configure(x => x.Basket = "documents"))
        .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
            folder.RootPath = @"C:\data\files"))))
    .AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
    {
        x.Endpoint = "http://localhost:9000";
        x.AccessKey = "ROOTUSER";
        x.SecretKey = "ChangeMe123";
        x.Bucket = "mybucket";
        x.Basket = "uploads";
    })));

// 2. Собираем гибридный контейнер (один вызов; второй бросает). Логирующие перехватчики опциональны.
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());

var host = builder.Build();
var storage = host.Services.GetRequiredService<IHybridFileStorage>();

// 3. Загрузка — уходит в первое записываемое хранилище корзины ("share" → in-memory).
using var stream = new MemoryStream("Hello, HybridFileStorage!"u8.ToArray());
var result = await storage.UploadAsync(
    basket: "share",
    input: new UploadFileInput { FileName = "hello.txt", TenantId = 42 },
    fileStream: stream,
    cancellationToken: ct);

Console.WriteLine(result.Id);  // mem://share/42/hello.txt

// 4. Скачивание — поток отдаётся вашему колбэку, гибридный слой его не буферизует.
bool wasFound = await storage.TryDownloadAsync(result.Id, async (fileStream, token) =>
{
    using var reader = new StreamReader(fileStream, Encoding.UTF8);
    Console.WriteLine(await reader.ReadToEndAsync(token));   // Hello, HybridFileStorage!
}, ct);

// 5. Удаление — это запись, поэтому read-only провайдеры пропускаются.
bool deleted = await storage.TryDeleteAsync(result.Id, ct);
```

По умолчанию действует `MultiTenant`. Для изоляции запросов настройте [тенантов](Registration-ru.md#тенанты) через `StrictMultiTenant` и `ITenantContext`.

#### Минимальная регистрация DI

Для быстрых настроек каждый провайдер имеет собственный метод расширения:

```csharp
// Только In-Memory
builder.Services.AddSaInMemoryFileStorage();

// Только файловая система
builder.Services.AddSaFileSystemFileStorage("files", b => b
    .Options(ob => ob.Configure(x => x.Basket = "documents"))
    .TempFolder(tb => tb.Options(ob => ob.Configure(folder =>
        folder.RootPath = @"C:\data\files"))));

// Только S3
builder.Services.AddSaS3FileStorage(o => o.Options(ob => ob.Configure(x =>
{
    x.Endpoint = "http://localhost:9000";
    x.AccessKey = "ROOTUSER";
    x.SecretKey = "ChangeMe123";
    x.Bucket = "mybucket";
    x.Basket = "uploads";
})));

// Затем регистрируем гибридный слой
builder.Services.AddSaHybridFileStorage(cfg => cfg.AddLogging());
```

## Ключевые возможности

- ✅ **Единый API** — Один интерфейс `IHybridFileStorage` для всех провайдеров
- ✅ **Изоляция Basket/Tenant** — Многопользовательская поддержка со scoped контейнерами
- ✅ **Failover** — Автоматическое переключение провайдера при отказе бэкенда
- ✅ **Потоковая передача** — Эффективная работа с памятью через `Stream`
- ✅ **Native AOT готово** — Полная совместимость с .NET 10 Native AOT
- ✅ **Пакетные операции** — Массовая обработка файлов с настраиваемым параллелизмом
- ✅ **Перехватчики (Interceptors)** — Хуки жизненного цикла загрузки/скачивания/удаления
- ✅ **Режим «только чтение»** — Защита от случайных модификаций

## Тенанты

Выберите один режим в единственном вызове `AddSaHybridFileStorage`.

| Настройка | Как выбирается тенант | Время жизни фасада |
|---|---|---|
| `b.UseTenancy(TenantMode.SingleTenant, tenantId: 42)` | Один фиксированный ID, по умолчанию 0 | Singleton |
| `b.UseTenancy(TenantMode.MultiTenant)` | Явный выбор через `storage.ForTenant(42).GetBasket("docs")`, `basket.ForTenant(42)`, `UploadFileInput.TenantId` или `FileId`. Без выбора используется 0 | Singleton |
| `b.UseTenancy(TenantMode.StrictMultiTenant)` | Текущий `ITenantContext.TenantId` из DI | Scoped |

Для совместимости без настройки действует `MultiTenant`. В этом режиме приложение само проверяет право выбрать тенанта.
В режимах `SingleTenant` и `StrictMultiTenant` загрузка с пропущенным `TenantId` получает ID фасада.
Явное значение 0 тоже проверяется. Чужой ID вызывает `UnauthorizedAccessException`, в том числе
в методах `Try`, при выборе корзины и смене назначения копии. В пакете ошибка попадает в `Failed`.

### Контекст запроса

```csharp
services.AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" });
services.AddScoped<ITenantContext, RequestTenant>();
services.AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant));
```

`RequestTenant` — реализация `ITenantContext` в приложении. Возвращайте неотрицательный ID
из проверенного контекста пользователя. При отсутствии идентификатора выбрасывайте исключение.
Значение 0 соответствует реальному тенанту. При первом разрешении хранилища в scope библиотека
запоминает ID. Смена ID в том же scope блокирует дальнейшие обращения. Без зарегистрированного
контекста разрешить строгий фасад нельзя. Для фоновых задач создавайте отдельный scope на тенанта.

В строгом режиме все четыре прикладных интерфейса разделяют один экземпляр на scope.
Не сохраняйте его, корзины или ссылки между запросами. Провайдеры и перехватчики общие.
Работа с `FileId` сохраняется, например `await storage.GetInfoAsync(id, ct)`.

### Административные операции

Административный доступ по умолчанию выключен. Для включения замените регистрацию
фасада выше следующим блоком. Контекст тенанта и провайдеры остаются зарегистрированными.
Классы политик и аудита реализует приложение.

```csharp
services.AddScoped<IStorageAdminAuthorization, AdminPolicy>();
services.AddScoped<IStorageAdminAudit, AuditSink>();
services.AddScoped<IStorageAdminRevocationAuthorization, RevocationPolicy>();
services.AddSaHybridFileStorage(b => b
    .UseTenancy(TenantMode.StrictMultiTenant)
    .EnableTenantAdmin(sessionTtl: TimeSpan.FromMinutes(5)));
```

Фабрика доступна в DI-scope. Получить `IHybridFileStorageAdmin` напрямую через DI нельзя.
Фабрика копирует запрос до первой проверки и вызывает `AdminPolicy.AuthorizeAsync` отдельно
для каждого тенанта и его набора прав. Политика должна разрешить **все** запрошенные флаги
текущему пользователю. Любой отказ блокирует выдачу всей сессии. Пустой запрос, повторный
ID, неизвестные и пустые права недопустимы. Изменения запроса после вызова не меняют права.

Для переноса папки между тенантами в корзине `documents` достаточно следующих прав.

```csharp
using static Sa.HybridFileStorage.StoragePermissions;
```

```csharp
var factory = scope.ServiceProvider.GetRequiredService<IHybridFileStorageAdminFactory>();
await using var admin = await factory.CreateAsync(
    new AdminAccessRequest()
        .ForTenant(42, Read | List | Delete)
        .ForTenant(100, Write),
    ct);

var sessionId = admin.SessionId;
var expiresAt = admin.ExpiresAt;
var source = admin.ForTenant(42).GetBasket("documents").Folder("reports");
var target = admin.ForTenant(100).GetBasket("documents").Folder("reports");
var options = new BatchOptions { MaxDegreeOfParallelism = 4 };
var result = await source.MoveToAsync(target, options, ct);
result.ThrowIfHasErrors();
```

| Операция | Источник | Назначение |
|---|---|---|
| Чтение, метаданные, поиск по пути | `Read` | — |
| Перечисление папки | `List` | — |
| Запись | — | `Write` |
| Удаление | `Delete` | — |
| Копирование файла | `Read` | `Write` |
| Перенос файла | `Read + Delete` | `Write` |
| Копирование или перенос папки | Те же права плюс `List` | `Write` |

Для ключа тенанта 42 доступны `await admin.CopyToTenantAsync(id, 100, "documents", ct)`
и `await admin.MoveToTenantAsync(id, 100, "documents", ct)`. В пакетах права проверяются
для каждого файла. Список ключей уже известен, поэтому `List` для него не требуется.
Права разных тенантов не объединяются. У остальных тенантов доступа нет.
По умолчанию `admin.GetBasket` и загрузка без ID выбирают первого тенанта запроса.
Для нескольких тенантов указывайте нужного явно.

### TTL и досрочный отзыв

Срок сессии начинается после авторизации. По умолчанию он равен 15 минутам,
диапазон от 1 мс до 4 294 967 294 мс. Срок задаёт приложение, используется `TimeProvider` из DI.
Передайте `SessionId` в доверенный контур управления. В другом scope того же приложения
можно досрочно закрыть сессию.

```csharp
var revoker = controlScope.ServiceProvider
    .GetRequiredService<IHybridFileStorageAdminRevoker>();
bool revoked = await revoker.RevokeAsync(sessionId, ct);
```

Для отзыва нужна отдельная политика `CanRevokeAsync`. Проверка выполняется до поиска
сессии. Без разрешения возникает `UnauthorizedAccessException`, неизвестная или закрытая
сессия возвращает `false`. Права на файлы сами по себе не дают права на отзыв.

Истечение TTL, отзыв, `DisposeAsync` и завершение исходного scope закрывают сессию.
Повторное использование её корзин, ссылок и операций по `FileId` вызывает
`ObjectDisposedException`. Сам ключ остаётся пригоден для другого разрешённого контекста.
Уже запущенные операции получают отмену через `CancellationToken`. Провайдеры и
пользовательские обработчики должны соблюдать токен. Отзыв не откатывает записанные
файлы и не гарантирует остановку ввода-вывода, игнорирующего отмену.

Реестр сессий локален для корневого DI-контейнера. В кластере направляйте команду
в процесс-владелец либо доставляйте её всем экземплярам через доверенный канал.
Автоматического межпроцессного отзыва нет.

### Аудит и границы доступа

Обязательный `IStorageAdminAudit.Record` получает решения политики, результаты операций,
отказы и одно событие закрытия с `EndReason` (`Disposed`, `Expired`, `Revoked`, `ScopeEnded`).
Связывайте события по `SessionId`. Добавляйте время и проверенную личность в приёмнике.
Он должен быть потокобезопасным и не выбрасывать исключения, включая вызовы из таймера.

`SingleTenant`, `StrictMultiTenant` и включение фабрики закрывают свойство `Storages`
и публичные регистрации встроенных `IFileStorage`, включая именованные. Собственные
провайдеры регистрируйте до фасада. Доступ к инфраструктурным клиентам, учётным данным
и конфигурации DI оставляйте доверенному коду. В режиме `MultiTenant` обычный фасад
по-прежнему разрешает явный выбор тенанта. Для изоляции запросов используйте строгий режим.
