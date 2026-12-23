# Locks, retries and utility classes

[← Sa — Shared Utilities](Readme.md) · [Русский](Classes-ru.md)

## Classes (namespace `Sa.Classes`)

### LockRenewer

Automatic lock extension with configurable renewal interval using `PeriodicTimer`.

| Method | Description |
|--------|-------------|
| `KeepLocked(TimeSpan, Func<CancellationToken, Task>, bool, CancellationToken)` | Runs a background task that periodically extends a lock. Returns `IAsyncDisposable` for clean shutdown. |
| `WaitForConditionAsync(Func<CancellationToken, Task<bool>>, TimeSpan, TimeSpan?, CancellationToken)` | Polls a predicate until it returns `true`, timeout expires, or cancellation is requested. |

```csharp
var disposable = LockRenewer.KeepLocked(
    lockExpiration: TimeSpan.FromSeconds(30),
    extendLocked: ct => db.ExtendLockAsync(resourceId, ct),
    blockImmediately: true);

// ... later
await disposable.DisposeAsync();
```

### MurmurHash3

Compact, fast hash function for type identification and partitioning.

| Method | Description |
|--------|-------------|
| `Hash32(ReadOnlySpan<byte>, uint)` | Computes a 32-bit MurmurHash3 hash with seed. StackAlloc-friendly. |

```csharp
var bytes = Encoding.UTF8.GetBytes("partition-key");
uint hash = MurmurHash3.Hash32(bytes, seed: 0);
int partitionIndex = (int)(hash % numberOfPartitions);
```

### Retry

Retry helpers with four strategies: **Constant**, **Linear**, **Exponential**, and **Jitter** (Azure-style decorrelated jitter).

#### Strategies

| Strategy | Parameters | Behavior |
|----------|------------|----------|
| `Constant` | `delay`, `fastFirst` | Fixed delay between retries. `fastFirst: true` skips initial delay. |
| `Linear` | `firstDelay`, `increment`, `maxDelay`, `count` | Delay increases linearly: `firstDelay + n * increment`, capped at `maxDelay`. |
| `Exponential` | `firstDelay`, `factor`, `maxDelay`, `count` | Delay doubles each attempt: `firstDelay * factor^n`, capped at `maxDelay`. |
| `Jitter` | `strategy`, `jitterSpan` | Applies random +/- jitter to any strategy's delay. |

#### Execution

| Method | Description |
|--------|-------------|
| `WaitAndRetry(IEnumerable<TimeSpan>, Func<Task>, CancellationToken)` | Executes a function with retry delays between attempts. Throws the last exception if cancelled during a delay after a failure. |

```csharp
// Exponential backoff: 100ms → 200ms → 400ms → 800ms → 1600ms (max)
var strategy = Retry.Exponential(firstDelay: TimeSpan.FromMilliseconds(100), count: 5);
await Retry.WaitAndRetry(strategy, () => CallExternalApiAsync(), cancellationToken);
```

### ResetLazy\<T\>

Lazily-evaluated, resettable cached value with three thread-safety modes.

| Property/Method | Description |
|-----------------|-------------|
| `Value` | Lazily initializes and returns the cached value. |
| `IsValueCreated` | `true` if the factory has been invoked. |
| `Load()` | Force initialization (no-op if already created). |
| `Reset()` | Clears the cache, optionally invoking a `valueReset` callback on the old value. |

```csharp
var lazy = new ResetLazy<MyConfig>(() => ConfigLoader.Load(), valueReset: cfg => cfg.Dispose());
var config = lazy.Value;        // first access triggers factory
lazy.Reset();                   // clears cache, calls Dispose on old config
config = lazy.Value;            // factory invoked again
```

### Levenshtein

Damerau-Levenshtein distance algorithm for string similarity comparison. Optimized with stackalloc for minimal allocations.

| Method | Description |
|--------|-------------|
| `Distance(string?, string?)` | Returns edit distance (0 = exact match). Null-safe. |
| `GetSimilarity(string?, string?)` | Returns similarity ratio 0.0–1.0 based on longest string. |
| `IsSimilar(string?, string?, double threshold)` | Checks if similarity ≥ threshold (default 0.8). |

#### Levenshtein.Matcher

Generic fuzzy matching over collections.

| Method | Description |
|--------|-------------|
| `FindMatches<T>(string?, IEnumerable<T>, Func<T, string?>, double, bool)` | Yields all matches above `similarityThreshold`. Normalizes by default. |
| `FindBestMatch<T>(...)` | Returns the single best match (highest similarity). |
| `FindBestMatch(IEnumerable<MatchResult<T>>)` | Selects best from pre-filtered matches. |
| `FindBestMatch(string?, params string?[])` | Overload for plain-string candidate arrays. Returns `(bestMatch, distance)`. |

```csharp
var best = Levenshtein.Matcher.FindBestMatch(
    source: "recieve",
    candidates: ["receive", "relief", "refuse"]);
// best.bestMatch == "receive", best.distance == 1

bool similar = Levenshtein.IsSimilar("hello", "hallo", threshold: 0.8);
// true
```

### MimeTypeMap

Comprehensive MIME type lookup by file extension or filename (1000+ mappings sourced from Windows Registry + IANA).

| Method | Description |
|--------|-------------|
| `TryGetMimeType(string, out string?)` | Looks up MIME type from filename or extension. Strips query strings automatically. |
| `GetMimeType(string)` | Same as `TryGetMimeType` but returns `"application/octet-stream"` on miss. |
| `GetExtension(string mimeType, bool throwErrorIfNotFound)` | Reverse lookup: MIME type → extension. |

```csharp
string? mime;
if (MimeTypeMap.TryGetMimeType("document.pdf", out mime))
{
    Console.WriteLine(mime); // "application/pdf"
}

string ext = MimeTypeMap.GetExtension("image/png"); // ".png"
```

### ProcessExecutor / IProcessExecutor

Asynchronous process executor with real-time output handling, stdin piping, and robust lifecycle management.

| Method | Description |
|--------|-------------|
| `ExecuteAsync(ProcessStartInfo, Action<string>?, Action<string>?, TimeSpan?, CancellationToken)` | Real-time stdout/stderr callbacks. |
| `ExecuteWithResultAsync(...)` | Captures full output into `ProcessExecutionResult`. |
| `ExecuteStdOutAsync(...)` | Streams stdout to a callback while piping stdin and collecting stderr. |

#### Public Types

| Type | Description |
|------|-------------|
| `ProcessExecutionResult` | Record: `(int ExitCode, string StandardOutput, string StandardError)` |
| `ProcessExecutionException` | Thrown on non-zero exit code with `Exitcode` property. |
| `ProcessExecutionResultException` | Wraps `ProcessExecutionResult` as an exception. |
| `ProcessStartException` | Thrown when `Process.Start()` fails. |
| `ProcessTimeoutException` | Thrown on execution timeout. |

```csharp
var result = await IProcessExecutor.Default.ExecuteWithResultAsync(new ProcessStartInfo
{
    FileName = "ffmpeg",
    Arguments = "-i input.mp4 -vn -ab 128k output.mp3",
    RedirectStandardOutput = true,
    RedirectStandardError = true
});

if (result.ExitCode != 0)
    Console.WriteLine(result.StandardError);
```
