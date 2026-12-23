# Resolve secrets and placeholders

[← Sa.Configuration](Readme.md) · [Русский](Secrets-ru.md)

## Secrets

### Where secrets come from

Sources are checked in order; the first hit wins:

| # | Source | Example |
|---|--------|---------|
| 1 | Command-line arguments | `--sa_pg_password=...` |
| 2 | Environment variables | `SA_PG_PASSWORD=...` |
| 3 | `.env.{env}` / `.env` | `SA_SECRETS_DECRYPTION_KEY=...` |
| 4 | `secrets.{client}.{env}.pub` / `secrets.{client}.pub` | encrypted client secrets |
| 5 | `secrets.{env}.pub` / `secrets.pub` | encrypted defaults |
| 6 | `secrets.{env}.txt` | plain file for one environment |
| 7 | `secrets.txt` | plain base file |

In short: the command line overrides everything, environment variables override files, an environment file overrides the base file.

`{env}` is `DOTNET_ENVIRONMENT` → `ASPNETCORE_ENVIRONMENT` → `environment`; if none is set, `Production` is used. For a short name like `dev`, set `DOTNET_ENVIRONMENT=dev` — the file names follow it.

### Placeholders

A plain `{{key}}` requires the secret to exist. When a setting is optional, write `{{?key}}`:

```json
{
  "optional_feature": "{{?feature_flag}}"
}
```

If `feature_flag` is found in no store, the whole string becomes `null` — no exception. Moreover, inside the configuration pipeline (`AddSaConfiguration` / `AddSaPostSecretProcessing`) **any** missing secret yields `null` rather than an error; the strict mode applies only to a direct `PopulateSecrets` call.

On substitution the value is trimmed and stripped of quotes `'`, `"`, `` ` ``. Nested placeholders expand up to 3 levels; a cycle produces a clear `InvalidOperationException`.

### Encrypted secrets

`secrets*.pub` files can be committed: values are encrypted with AES-256-GCM while key names and comments stay readable. The decryption key comes from environment variables:

```bash
export SA_SECRETS_DECRYPTION_CLIENT=lsr
export SA_SECRETS_DECRYPTION_KEY=...        # or base64:<32-byte key>
# the same variables can go into .env (the .env itself is not committed)
```

```bash
./build-sh/do-secrets.sh encrypt secrets.txt --client lsr --env dev -o secrets.lsr.dev.pub
./build-sh/do-secrets.sh decrypt secrets.lsr.dev.pub
./build-sh/do-secrets.sh check
```

If an encrypted file exists but the key is missing, the app **fails at startup** — there is no silent fallback to plaintext.

How the format works, which encoding pitfalls exist and how decryption behaves — in [SecretStore/Readme.md](SecretStore/EncryptedFiles.md#encodings-and-value-format).

### Secrets outside `IConfiguration`

Sometimes secrets are needed outside configuration — in a console tool, for instance. Then `Secrets` is used directly:

```csharp
using Sa.Configuration.SecretStore;

// Default chain: CLI → ENV → .env → secrets*.pub → secrets.{env}.txt → secrets.txt
var secrets = Secrets.CreateDefault();

string? connection = secrets.PopulateSecrets("Server={{host}};Pwd={{sa_pg_password}}");
string? password   = secrets.GetSecret("sa_pg_password");
```

A custom chain is any `ISecretStore` (file, environment variables, arguments, in-memory) plus `AddStore(...)`; priority is LIFO, the store added last wins. The base file name and the environment are options:

```csharp
var secrets = new Secrets(new FileSecretStore("my-secrets.txt"));
secrets.AddStore(new InMemorySecretStore().AddSecret("override_key", "override_value"));

var custom = Secrets.CreateDefault(new SecretOptions
{
    FileName = "app-secrets.txt",
    EnvironmentName = "Staging",
});
```

Details and the built-in stores — in [SecretStore/Readme.md](SecretStore/Readme.md).

## Encodings and value format

Encodings, the `ENC1:` format, payload length, Unicode behaviour and `.env` rules are described in [SecretStore/Readme.md](SecretStore/EncryptedFiles.md#encodings-and-value-format).
