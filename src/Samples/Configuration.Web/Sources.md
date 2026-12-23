# Configure the source chain

[← Configuration.Web](README.md) · [Русский](Sources-ru.md)

## Configuration Chain

The placeholder format `{{key}}` resolves values from the chained secret stores in order:

1. **CLI Arguments** — e.g., `/sa_secret:"Override from CLI"`
2. **Environment Variables** — e.g., `SA_SECRET="My Secret"`
3. **`.env.{env}` / `.env`** — local overrides (the key can also live here)
4. **`secrets.{client}.{env}.pub` / `secrets.{client}.pub`** — committed encrypted secrets
5. **`secrets.{env}.txt` / `secrets.txt`** — plaintext files (`key=value`, `#` comments, quotes trimmed)

Optional variant `{{?key}}` returns `null` instead of throwing if the key is missing.

### Encrypted secrets layer (demo)

This sample commits `secrets.lsr.Development.pub` on purpose. It is encrypted with
`AES-256-GCM` and overrides `sa_secret` from `secrets.txt`. The decryption key is public:
`demo-only-not-for-production` (see `.env.example` and `Properties/launchSettings.json`).

> **DEMO ONLY.** A real project keeps the key in CI/CD or a secret manager and never commits it.
> Encrypted files themselves are safe to commit.

Encrypt/decrypt/check with the repository script:

```bash
# Edit secrets.txt, then re-encrypt it for client "lsr" and environment "Development"
SA_SECRETS_DECRYPTION_KEY=demo-only-not-for-production \
  ./build-sh/do-secrets.sh encrypt src/Samples/Configuration.Web/secrets.txt \
  --client lsr --env Development \
  -o src/Samples/Configuration.Web/secrets.lsr.Development.pub

# Verify every encrypted file decrypts with the available key
./build-sh/do-secrets.sh check src/Samples/Configuration.Web/secrets*.pub
```

The decrypted value of `sa_secret` is shown on `/settings` as `ENCRYPTED DEMO SECRET`.

### Example: secrets.txt

```
sa_pg_host=localhost
sa_pg_user=postgres
sa_pg_password=postgres
sa_pg_port=5432
sa_pg_database=postgres
sa_pg_schema=public

sa_secret= "TOP SECRET!"
```

### Example: appsettings.json with Placeholders

```json
{
  "secret": "{{sa_secret}}",
  "sa": {
    "pg": {
      "connection": "User ID={{sa_pg_user}};Password={{sa_pg_password}};Host={{sa_pg_host}}"
    }
  }
}
```
