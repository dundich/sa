# Sa.Data.PostgreSql

[English](Readme.md)

Лёгкая обёртка над Npgsql для типичных операций с PostgreSQL — без ORM overhead, с поддержкой DI, AOT и минимальными аллокациями.

Для каждой БД используйте один источник данных и его пул подключений. Проверьте соединение запросом `SELECT 1`, затем добавляйте прикладные запросы.

## Установка

```bash
dotnet add package Sa.Data.PostgreSql
```

## Сравнение методов

| Метод | Возврат | Когда использовать |
|-------|---------|-------------------|
| `ExecuteNonQuery` | `int` (строки) | INSERT / UPDATE / DELETE / DDL |
| `ExecuteScalar` | `object?` | Одиночное значение, нужна ручная casts |
| `ExecuteScalarTyped<T>` | `T` | Одиночное значение с авто-кастомом (Guid, DateTime, DateTimeOffset, DateOnly) |
| `ExecuteReader` | `int` (строки) | Потоковая обработка, много строк |
| `ExecuteReaderList<T>` | `List<T>` | Маленький результат, собрать всё |
| `ExecuteReaderFirst<T>` | `T` | Первая строка, первый столбец |
| `BeginBinaryImport` | `ulong` (строки) | Массовый импорт через COPY BINARY |

## Проверка подключения

Задайте строку подключения к тестовой БД в переменной окружения `PG_CONNECTION`.

```csharp
using Sa.Data.PostgreSql;

await using var db = IPgDataSource.Create(Environment.GetEnvironmentVariable("PG_CONNECTION")!);
Console.WriteLine(await db.ExecuteScalarTypedAsync<int>("SELECT 1"));
```

## Оглавление

- [Подключение одной или нескольких БД](Registration-ru.md)
- [Команды и чтение строк](Queries-ru.md)
- [Бинарный импорт, повторы и транзакции](Transactions-ru.md)

## Общий пул

`PgDataSourceResolver.SharesPool(first, second)` распознаёт один и тот же источник и обёртки
`IPgDataSource.Create(pool)` над одним пулом Npgsql. Совпадения строк подключения недостаточно.
Проверка не открывает соединение и не меняет владельца пула.

## Лицензия

MIT
