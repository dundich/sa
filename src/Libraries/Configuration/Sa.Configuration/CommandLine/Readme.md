# Arguments — Command-Line Parsing

[Русский](Readme-ru.md)

Parse and consume command-line arguments in .NET apps with a simple dictionary-like API. Supports `--flag=value`, `--flag value`, short options (`-x`), and typed getters.

## Quick Start

```csharp
using Sa.Configuration.CommandLine;

// Parse args (defaults to Environment.GetCommandLineArgs())
var args = new Arguments(args);

// Indexer access (returns null if absent) — keys have leading dashes stripped
string? db    = args["config_db"];
string? file  = args["config_file"];
bool?   debug = args.GetBool("debug");     // true/1/yes/on → true; null if absent

// Typed helpers (return nullable, null on missing/invalid)
int?     port    = args.GetInt("port");
float?   timeout = args.GetFloat("timeout");
long?    offset  = args.GetLong("offset");
TimeSpan? ttl    = args.GetTimeSpan("ttl");
bool?    verbose = args.GetBool("v");      // "true"/"1"/"yes"/"on" → true
```

### Minimal Console App

```csharp
using Sa.Configuration.CommandLine;

var arguments = new Arguments(args);

Console.WriteLine($"DB:    {arguments["db"]    ?? "(default)"}");
Console.WriteLine($"Port:  {arguments.GetInt("port")    ?? 5432}");
Console.WriteLine($"Debug: {arguments.GetBool("debug") == true}");
Console.WriteLine($"TTL:   {arguments.GetTimeSpan("ttl") ?? TimeSpan.Zero}");
```

Run:

```bash
dotnet run -- --db mydb --port 9999 --debug --ttl 00:05:00 -v
```

Output:

```
DB:    mydb
Port:  9999
Debug: True
TTL:   00:05:00
```

## Supported Formats

| Format | CLI Input | Dictionary Key | Value |
|--------|-----------|---------------|-------|
| Long flag + space | `--key value` | `"key"` | `"value"` |
| Equals sign | `--key=value` | `"key"` | `"value"` |
| Short flag + space | `-k value` | `"k"` | `"value"` |
| Short equals | `-k=v` | `"k"` | `"v"` |
| Boolean flag | `--debug` | `"debug"` | `"true"` |
| Quoted value | `--name "hello world"` | `"name"` | `"hello world"` |
| Negative value | `--offset -5` | `"offset"` | `"-5"` |

## Guides

- [Parse keys and handle edge cases](Parsing.md)
- [Pass arguments to a .NET host](Hosting.md)
