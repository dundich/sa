# Extension methods

[← Sa — Shared Utilities](Readme.md) · [Русский](Extensions-ru.md)

## Extensions (namespace `Sa.Extensions`)

### DateTimeExtensions

| Method | Description |
|--------|-------------|
| `ToUnixTimestamp(bool isInMilliseconds)` | Converts `DateTime` to Unix epoch seconds or milliseconds. Auto-converts non-UTC to UTC. |
| `StartOfDay()` | Returns `DateTimeOffset` at midnight with same offset. |
| `EndOfDay()` | Returns `DateTimeOffset` at the start of the next day (exclusive upper bound). |
| `StartOfMonth()` / `EndOfMonth()` | First/next-day-of-month boundaries. |
| `StartOfYear()` / `EndOfYear()` | First/next-year boundaries. |

```csharp
var ts = DateTime.UtcNow.ToUnixTimestamp();           // seconds
var ms = someDate.ToUnixTimestamp(isInMilliseconds);  // milliseconds
var today = dto.StartOfDay();
```

### NumericExtensions

| Method | Description |
|--------|-------------|
| `ToDateTimeFromUnixTimestamp(this uint)` | Unix timestamp → UTC `DateTime` (auto-detects seconds vs milliseconds). |
| `ToDateTimeFromUnixTimestamp(this long)` | Same for signed 64-bit. |
| `ToDateTimeFromUnixTimestamp(this ulong)` | Unsigned 64-bit. |
| `ToDateTimeFromUnixTimestamp(this double)` | Floating-point seconds, truncated to long. |
| `ToDateTimeFromUnixTimestamp(this string)` | Parses string → long → DateTime; returns `null` on parse failure. |
| Nullable overloads (`long?`, `ulong?`, `double?`) | Return `null` when input is `null`. |
| `ToDateTimeOffsetFromUnixTimestamp(this long)` | Timestamp → `DateTimeOffset`. |

```csharp
DateTime dt = 1700000000L.ToDateTimeFromUnixTimestamp();
DateTime? maybe = "1700000000".ToDateTimeFromUnixTimestamp();  // not null
```

### EnumerableExtensions

| Method | Description |
|--------|-------------|
| `JoinByString<T>(IEnumerable<T>, string?)` | Joins elements using `string.Join`. Null-safe. |
| `JoinByString<T>(IEnumerable<T>, Func<T,T>, string?)` | Maps then joins. Fast path uses `ICollection<T>.Count` for pre-allocation. |
| `JoinByString<T>(IEnumerable<T>, Func<T,int,T>, string?)` | Map-with-index then join. |

```csharp
var csv = new[] { 1, 2, 3 }.JoinByString(", ");     // "1, 2, 3"
var joined = items.JoinByString(x => x.Name, "|");   // "Name1|Name2|..."
```

### ExceptionExtensions

| Method | Description |
|--------|-------------|
| `IsCritical(this Exception)` | Returns `true` for fatal CLR exceptions: `OutOfMemoryException`, `StackOverflowException`, `AppDomainUnloadedException`, `BadImageFormatException`, `CannotUnloadAppDomainException`, `InvalidProgramException`, `ThreadAbortException`. |
| `GetErrorMessages(this Exception)` | Concatenates all exception messages from root cause to outermost, one per line. |

```csharp
if (ex.IsCritical()) Environment.FailFast(ex.Message);
Console.WriteLine(ex.GetErrorMessages());
```

### SpanExtensions

| Method | Description |
|--------|-------------|
| `GetChunks<T>(Memory<T>, int)` | Yields `Memory<T>` chunks via iterator. |
| `GetChunksArray<T>(Memory<T>, int)` | Materialized `Memory<T>[]` with pre-allocated capacity. |
| `SelectWhere<T,TResult>(Span<T>, Func<T,int,TResult>, Func<TResult,int,bool>?)` | Combined Select+Where with index on `Span<T>`. Returns trimmed array. |
| `SelectWhere<T,TResult>(Span<T>, Func<T,TResult>, Func<TResult,bool>?)` | Same without index. |
| `SelectWhere<T,TResult>(ReadOnlySpan<T>, ...)` | Overloads for `ReadOnlySpan<T>`. |

```csharp
var chunks = someMemory.GetChunksArray(256);       // Memory<byte>[]
var filtered = span.SelectWhere(x => x * 2, v => v > 10);
```

### StringExtensions

| Method | Description |
|--------|-------------|
| `NullIfEmpty(this string?)` | Returns `null` if the string is null, empty, or whitespace-only. Otherwise returns the original. |
| `NormalizeWhiteSpace(bool isTrimmed)` | Collapses consecutive whitespace/separators/control chars into a single space. Zero-allocation fast path for clean strings. |
| `NormalizeWhiteSpaceSpan(ReadOnlySpan<char>, Span<char>, bool)` | Span-based zero-allocation variant. Writes into destination buffer, returns written length. |
| `GetMurmurHash3(uint seed)` | Computes MurmurHash3 of UTF-8 encoding without allocating a byte array. StackAlloc up to 512 bytes. |

```csharp
string? cleaned = "  hello   world  ".NormalizeWhiteSpace();  // "hello world"
uint hash = "key".GetMurmurHash3(seed: 42);
string? blank = "   ".NullIfEmpty();  // null
```

### StrToExtensions

Safe parsing extensions returning nullable result (`T?`) — never throw on bad input.

| Method | Input Type | Returns |
|--------|-----------|---------|
| `StrToBool(string? / ReadOnlySpan<char>)` | string / span | `bool?` |
| `StrToInt(string? / ReadOnlySpan<char>)` | string / span | `int?` |
| `StrToShort(string? / ReadOnlySpan<char>)` | string / span | `short?` |
| `StrToUShort(string? / ReadOnlySpan<char>)` | string / span | `ushort?` |
| `StrToLong(string? / ReadOnlySpan<char>)` | string / span | `long?` |
| `StrToULong(string? / ReadOnlySpan<char>)` | string / span | `ulong?` |
| `StrToDouble(string? / ReadOnlySpan<char>)` | string / span | `double?` |
| `StrToGuid(string? / ReadOnlySpan<char>)` | string / span | `Guid?` |
| `StrToBytes(string, Encoding?)` | string | `byte[]` (UTF-8 by default) |
| `StrToEnum<T>(string?, T defaultValue)` | string? | `T` (возвращает `defaultValue` при неудаче, case-insensitive) |
| `StrToDate(string? / ReadOnlySpan<char>, IFormatProvider?, DateTimeStyles)` | string / span | `DateTime?` — tries ~60 date formats including ISO 8601 round-trip |

```csharp
int? port = "8080".StrToInt();              // 8080
Guid? id = "not-a-guid".StrToGuid();        // null
DateTime? dt = "2024-01-15".StrToDate();    // parsed or null
string? mode = "red".StrToEnum("black");  // "red" (case-insensitive)
```

### JsonExtensions

| Method | Description |
|--------|-------------|
| `ToJson<T>(T, JsonSerializerOptions?)` | Serializes to JSON string. |
| `FromJson<T>(string, JsonSerializerOptions?)` | Deserializes from JSON string. |

Both methods carry `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]` attributes for AOT compatibility warnings. See `JsonHttpResultTrimmerWarning.SerializationUnreferencedCodeMessage` / `SerializationRequiresDynamicCodeMessage` for guidance.
