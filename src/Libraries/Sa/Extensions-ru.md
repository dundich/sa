# Методы расширения

[← Sa — Общие утилиты](Readme-ru.md) · [English](Extensions.md)

## Расширения (пространство имён `Sa.Extensions`)

### DateTimeExtensions

| Метод | Описание |
|--------|-------------|
| `ToUnixTimestamp(bool isInMilliseconds)` | Преобразует `DateTime` в Unix epoch в секундах или миллисекундах. Не-UTC автоматически конвертируется в UTC. |
| `StartOfDay()` | Возвращает `DateTimeOffset` с полночью и тем же смещением. |
| `EndOfDay()` | Возвращает `DateTimeOffset` с началом следующего дня (верхняя граница не включается). |
| `StartOfMonth()` / `EndOfMonth()` | Границы первого/следующего дня месяца. |
| `StartOfYear()` / `EndOfYear()` | Границы первого/следующего года. |

```csharp
var ts = DateTime.UtcNow.ToUnixTimestamp();           // секунды
var ms = someDate.ToUnixTimestamp(isInMilliseconds);  // миллисекунды
var today = dto.StartOfDay();
```

### NumericExtensions

| Метод | Описание |
|--------|-------------|
| `ToDateTimeFromUnixTimestamp(this uint)` | Unix timestamp → UTC `DateTime` (автоопределение секунд или миллисекунд). |
| `ToDateTimeFromUnixTimestamp(this long)` | То же для знакового 64-бит. |
| `ToDateTimeFromUnixTimestamp(this ulong)` | Для беззнакового 64-бит. |
| `ToDateTimeFromUnixTimestamp(this double)` | Вещественные секунды, усечение до long. |
| `ToDateTimeFromUnixTimestamp(this string)` | Парсит строку → long → DateTime; возвращает `null` при неудаче. |
| Nullable-перегрузки (`long?`, `ulong?`, `double?`) | Возвращают `null` при `null` на входе. |
| `ToDateTimeOffsetFromUnixTimestamp(this long)` | Timestamp → `DateTimeOffset`. |

```csharp
DateTime dt = 1700000000L.ToDateTimeFromUnixTimestamp();
DateTime? maybe = "1700000000".ToDateTimeFromUnixTimestamp();  // не null
```

### EnumerableExtensions

| Метод | Описание |
|--------|-------------|
| `JoinByString<T>(IEnumerable<T>, string?)` | Склеивает элементы через `string.Join`. Безопасно к `null`. |
| `JoinByString<T>(IEnumerable<T>, Func<T,T>, string?)` | Сначала преобразует, затем склеивает. Быстрый путь использует `ICollection<T>.Count` для предаллокации. |
| `JoinByString<T>(IEnumerable<T>, Func<T,int,T>, string?)` | Преобразование с индексом, затем склейка. |

```csharp
var csv = new[] { 1, 2, 3 }.JoinByString(", ");     // "1, 2, 3"
var joined = items.JoinByString(x => x.Name, "|");   // "Name1|Name2|..."
```

### ExceptionExtensions

| Метод | Описание |
|--------|-------------|
| `IsCritical(this Exception)` | Возвращает `true` для фатальных исключений CLR: `OutOfMemoryException`, `StackOverflowException`, `AppDomainUnloadedException`, `BadImageFormatException`, `CannotUnloadAppDomainException`, `InvalidProgramException`, `ThreadAbortException`. |
| `GetErrorMessages(this Exception)` | Склеивает все сообщения исключений от первопричины к внешнему, по одному на строку. |

```csharp
if (ex.IsCritical()) Environment.FailFast(ex.Message);
Console.WriteLine(ex.GetErrorMessages());
```

### SpanExtensions

| Метод | Описание |
|--------|-------------|
| `GetChunks<T>(Memory<T>, int)` | Перечисляет чанки `Memory<T>` через итератор. |
| `GetChunksArray<T>(Memory<T>, int)` | Материализованный `Memory<T>[]` с предварительно выделенной ёмкостью. |
| `SelectWhere<T,TResult>(Span<T>, Func<T,int,TResult>, Func<TResult,int,bool>?)` | Комбинированный Select+Where с индексом для `Span<T>`. Возвращает усечённый массив. |
| `SelectWhere<T,TResult>(Span<T>, Func<T,TResult>, Func<TResult,bool>?)` | То же без индекса. |
| `SelectWhere<T,TResult>(ReadOnlySpan<T>, ...)` | Перегрузки для `ReadOnlySpan<T>`. |

```csharp
var chunks = someMemory.GetChunksArray(256);       // Memory<byte>[]
var filtered = span.SelectWhere(x => x * 2, v => v > 10);
```

### StringExtensions

| Метод | Описание |
|--------|-------------|
| `NullIfEmpty(this string?)` | Возвращает `null`, если строка `null`, пуста или состоит только из пробелов. Иначе возвращает исходную. |
| `NormalizeWhiteSpace(bool isTrimmed)` | Схлопывает последовательные пробелы/разделители/управляющие символы в один пробел. Безаллокационный быстрый путь для «чистых» строк. |
| `NormalizeWhiteSpaceSpan(ReadOnlySpan<char>, Span<char>, bool)` | Span-вариант без аллокаций. Пишет в буфер назначения, возвращает длину. |
| `GetMurmurHash3(uint seed)` | Вычисляет MurmurHash3 UTF-8 представления без аллокации массива байтов. StackAlloc до 512 байт. |

```csharp
string? cleaned = "  hello   world  ".NormalizeWhiteSpace();  // "hello world"
uint hash = "key".GetMurmurHash3(seed: 42);
string? blank = "   ".NullIfEmpty();  // null
```

### StrToExtensions

Безопасные парсинг-расширения, возвращающие nullable-результат (`T?`) — никогда не бросают исключение на некорректном вводе.

| Метод | Тип входа | Возвращает |
|--------|-----------|---------|
| `StrToBool(string? / ReadOnlySpan<char>)` | строка / span | `bool?` |
| `StrToInt(string? / ReadOnlySpan<char>)` | строка / span | `int?` |
| `StrToShort(string? / ReadOnlySpan<char>)` | строка / span | `short?` |
| `StrToUShort(string? / ReadOnlySpan<char>)` | строка / span | `ushort?` |
| `StrToLong(string? / ReadOnlySpan<char>)` | строка / span | `long?` |
| `StrToULong(string? / ReadOnlySpan<char>)` | строка / span | `ulong?` |
| `StrToDouble(string? / ReadOnlySpan<char>)` | строка / span | `double?` |
| `StrToGuid(string? / ReadOnlySpan<char>)` | строка / span | `Guid?` |
| `StrToBytes(string, Encoding?)` | строка | `byte[]` (по умолчанию UTF-8) |
| `StrToEnum<T>(string?, T defaultValue)` | строка? | `T` (возвращает `defaultValue` при неудаче, case-insensitive) |
| `StrToDate(string? / ReadOnlySpan<char>, IFormatProvider?, DateTimeStyles)` | строка / span | `DateTime?` — перебирает ~60 форматов дат, включая ISO 8601 round-trip |

```csharp
int? port = "8080".StrToInt();              // 8080
Guid? id = "not-a-guid".StrToGuid();        // null
DateTime? dt = "2024-01-15".StrToDate();    // распарсено или null
string? mode = "red".StrToEnum("black");  // "red" (case-insensitive)
```

### JsonExtensions

| Метод | Описание |
|--------|-------------|
| `ToJson<T>(T, JsonSerializerOptions?)` | Сериализует в JSON-строку. |
| `FromJson<T>(string, JsonSerializerOptions?)` | Десериализует из JSON-строки. |

Оба метода помечены атрибутами `[RequiresUnreferencedCode]` и `[RequiresDynamicCode]` для предупреждений совместимости с AOT. См. `JsonHttpResultTrimmerWarning.SerializationUnreferencedCodeMessage` / `SerializationRequiresDynamicCodeMessage`.
