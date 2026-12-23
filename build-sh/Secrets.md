# Manage local secrets

[← build scripts (bash)](readme.md)

## Secrets tooling

`do-secrets.sh` wraps `tools/secrets.cs` — a .NET 10 file-based app that references
`src/Libraries/Configuration/Sa.Configuration/Sa.Configuration.csproj`, so it always uses the in-repo format.

- The key is read from `SA_SECRETS_DECRYPTION_KEY` (or `SA_SECRETS_DECRYPTION_KEY_<CLIENT>`),
  from `--key-file`, from `.env`, or typed interactively. `--key` is rejected on purpose:
  a command-line key leaks through process listings and shell history.
- `check` infers the client/environment from each file header, verifies decryption and exits
  non-zero on the first failure — suitable for CI.
- `encrypt` takes a plaintext `key=value` file and writes `ENC1:` values; comments and blank
  lines are preserved. Use it to re-encrypt after editing the plaintext source.
