# Parse keys and handle edge cases

[← Arguments — Command-Line Parsing](Readme.md) · [Русский](Parsing-ru.md)

## Features

- **Dictionary-like API**: access parsed arguments with `args["key"]` and typed getters
- **Multiple formats**: `--flag=value`, `--flag value`, short options (`-x`)
- **`__` as `:`**: a double underscore in a parameter name is the environment-variable spelling of the configuration separator, so `--sa__pg__host` is read as `sa:pg:host`
- **Typed getters**: `GetBool`, `GetInt`, `GetFloat`, `GetLong`, `GetTimeSpan`

Tokens that look like negative numbers (e.g. `-5`, `--1.5`) are treated as **values**, not flags.

> **Key detail:** the parser strips leading dashes from parameter names. When you access a value, use the key **without** leading `-` or `--`.
> Example: `--config_db` in CLI → `args["config_db"]` in code. `-v` in CLI → `args["v"]` in code.

> **`__` as `:`:** a double underscore in a parameter name is the environment-variable spelling of the
> configuration separator, so `--sa__pg__host` is stored and read as `sa:pg:host` — the same convention
> `AddEnvironmentVariables()` applies. See [Key Separators](#key-separators).

## Key Separators

A double underscore in a parameter name is the environment-variable spelling of the configuration
separator `:`, so it is stored and read as `:` — the same convention `AddEnvironmentVariables()`
applies:

| CLI Input | Key in the dictionary | Read as |
|-----------|----------------------|---------|
| `--sa__pg__host` | `"sa:pg:host"` | `args["sa:pg:host"]` or `args["sa__pg__host"]` |
| `--config_db` | `"config_db"` | unchanged — a single underscore is data, not a separator |

Storage is always in canonical `:` form, so `args.Parameters` never contains a `__` spelling.
Reads are normalized the same way, so both `args["sa__pg__host"]` and `args["sa:pg:host"]` resolve
to the same value, and the typed getters (`GetInt`, `GetBool`, …) follow the same rule. The
replacement is pairwise, exactly like the environment provider: four underscores become two
delimiters (`--a____b` → `a::b`).

Example:

```bash
dotnet run -- --sa__pg__host db.internal --sa__pg__port 5432 --config_db mydb
```

```csharp
var args = new Arguments(args);

args["sa:pg:host"];   // "db.internal"  — read as sa:pg:host
args["sa:pg:port"];   // "5432"         — read as sa:pg:port
args["config_db"];    // "mydb"         — single underscore is data, unchanged
```

## API Reference

### Constructor

```csharp
public Arguments(params string[] args)
```

Creates an instance from a list of argument strings.

### Static Factory

```csharp
public static Arguments CreateDefault(string[]? args = null)
```

Shortcut that uses `Environment.GetCommandLineArgs()` when `args` is null.

```csharp
var args = Arguments.CreateDefault();   // uses Environment.GetCommandLineArgs()
```

### Indexer

```csharp
public string? this[string param] { get; }
```

Returns the value for a parameter name, or `null` if not found. Keys are stored without leading dashes.

```csharp
var db = args["database"];   // null if --database was never passed
```

The key is normalized before the lookup, so `args["sa__pg__host"]` and `args["sa:pg:host"]` are
interchangeable — see [Key Separators](#key-separators).

### Contains

```csharp
public bool Contains(string param)           // true if key exists (even if value is empty)
```

### Typed Getters

All return `T?` (nullable) and yield `null` when the parameter is absent or unparsable.

| Method | Return Type | Example |
|--------|-------------|---------|
| `GetBool(string)` | `bool?` | `args.GetBool("verbose")` — accepts `true/1/yes/on` |
| `GetInt(string)`  | `int?`  | `args.GetInt("port")` |
| `GetFloat(string)`| `float?`| `args.GetFloat("ratio")` |
| `GetLong(string)` | `long?` | `args.GetLong("offset")` |
| `GetTimeSpan(string)` | `TimeSpan?` | `args.GetTimeSpan("delay")` |

All numeric parsing uses `CultureInfo.InvariantCulture`.

### Raw Parameters

```csharp
public IReadOnlyDictionary<string, string?> Parameters { get; }
```

Returns the full dictionary of parsed parameters. Keys are stored without leading dashes.

## Edge Cases

| CLI Input | Dictionary Key | Value |
|-----------|---------------|-------|
| `--flag` (no value) | `"flag"` | `"true"` |
| `--flag=` (empty) | `"flag"` | `""` |
| `--flag "quoted value"` | `"flag"` | `"quoted value"` |
| `-short=value` | `"short"` | `"value"` |
| `--key -5` | `"key"` | `"-5"` |
| `-1`, `--1`, `-1.5`, `-1.5` (token after a flag) | appended to the previous key | negative number value |
| Unknown format | Ignored silently | — |
