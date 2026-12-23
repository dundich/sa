# Pass arguments to a .NET host

[← Arguments — Command-Line Parsing](Readme.md) · [Русский](Hosting-ru.md)

## Integration with Microsoft.Extensions.Configuration

Register command-line arguments as an `IConfiguration` source:

```csharp
using Microsoft.Extensions.Configuration;
using Sa.Configuration.CommandLine;

var configuration = new ConfigurationBuilder()
    .AddSaCommandLine(args)        // <-- adds CLI args as config source
    .AddJsonFile("appsettings.json", optional: true)
    .Build();

// Access via IConfiguration indexer — keys still have dashes stripped
var db = configuration["db"];
var port = configuration["port"];
```

Like the indexer, `configuration["sa__pg__host"]` and `configuration["sa:pg:host"]` resolve the
same value, because the provider normalizes the requested key — see [Key Separators](Parsing.md#key-separators).

Order matters: sources registered **later** override earlier ones. Place `AddSaCommandLine` before JSON/file sources if you want CLI to win:

```csharp
new ConfigurationBuilder()
    .AddJsonFile("appsettings.json")      // base defaults
    .AddSaCommandLine(args)                // overrides from CLI
    .Build();
```

## Running the Application

### From terminal

```bash
# Long flags with space separator
dotnet run --project MyApp.dll --db production --port 5432 --debug

# Equals syntax
dotnet run --project MyApp.dll --db=production --port=5432

# Mixed formats
dotnet run -- -d --db=prod -p 3306 --ttl 30s
```

### From Visual Studio / VS Code

Set arguments in launchSettings.json:

```json
{
  "profiles": {
    "MyApp": {
      "commandName": "Project",
      "commandLineArgs": "--db test --port 9999 --debug --ttl 00:01:00"
    }
  }
}
```
