# Sa — Shared Utilities

[Русский](Readme-ru.md)

Core utility library for the **Sa** ecosystem. Contains shared classes and extension methods consumed by other packages via `<Compile Include="..." Link="..."/>`. Targets **.NET 10.0**, **Native AOT compatible**.

These sources are compiled into several packages. Edit the shared file once and test each consumer.

## Range & Section Types (namespace `Sa.Classes`)

Interval types for defining retry delays, batch sizes, and other bounded ranges.

### LimSection\<T\>

Closed interval `[min, max]`.

| Member | Description |
|--------|-------------|
| Constructor `(T min, T max)` | Creates a closed interval. Throws if `min > max`. |
| `Min` / `Max` | Interval boundaries. |

### HalfSection\<T\>

Half-open intervals: `OpenMin(min)` = `(min, ∞)` or `OpenMax(max)` = `(-∞, max]`.

| Member | Description |
|--------|-------------|
| `Kind` | `OpenMin` or `OpenMax`. |
| `Bound` | The finite boundary value. |

### Section\<T\>

Union type wrapping `LimSection<T>` or `HalfSection<T>`. Unified extension methods:

| Extension | Description |
|-----------|-------------|
| `Contains(Range<T>, T)` | Checks if value falls within the section. |
| `Expand<T>(Section<T>, T, T)` | Widens the section to include new bounds. |
| `Shrink<T>(Section<T>, T, T)` | Narrows the section. |
| `Center<T>(Section<T>)` | Midpoint of a `LimSection`. |
| `Width<T>(LimSection<T>)` | Distance between min and max. |
| `ApplyToBounds<T>(Section<T>, T, T)` | Clamps arbitrary bounds to the section. |
| `WithinBounds<T>(Section<T>, T, T)` | Checks if two values fit inside the section. |
| `Overlaps<T>(Section<T>, Section<T>)` | Tests intersection between sections. |
| `MergeSections<T>(Section<T>, Section<T>)` | Creates a section covering both inputs. |
| `GenerateValues<T>(Section<T>, int, Func<T, T, IEnumerable<T>>)` | Generates N values spanning the section (for LINQ `Range`). |

```csharp
// Retry delays from 100ms to 5 seconds
Section<TimeSpan> delays = new LimSection<TimeSpan>(
    TimeSpan.FromMilliseconds(100),
    TimeSpan.FromSeconds(5));

bool inRange = delays.Contains(TimeSpan.FromSeconds(1)); // true
```

## Architecture Notes

- All types are **internal** except where explicitly marked public (`ProcessExecutionResult`, `ProcessExecutionException`, etc.)
- Shared via `<Compile Include="..." Link="..." />` pattern — linked into downstream projects, not referenced as NuGet packages
- Fully **Native AOT compatible** — no reflection-based serialization, no dynamic IL generation
- Zero-dependency: no external NuGet packages

## Guides

- [Locks, retries and utility classes](Classes.md)
- [Extension methods](Extensions.md)
