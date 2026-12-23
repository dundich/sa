# Rename keys and transform values

[← Sa.Configuration](Readme.md) · [Русский](Keys-ru.md)

## Key aliases

One setting is sometimes named differently in different systems: PHP or the database uses the flat `auth_base_url`, while C# prefers the path `sa:scope:api:auth:base_url`. An alias links the two names without rewriting either the config or the code:

```csharp
using Sa.Configuration;

builder.Configuration.AddSaConfiguration(new SecretOptions
{
    KeyAliases = new KeyAliasOptions
    {
        KeyAliases =
        {
            ["sa:scope:api:auth:base_url"] = "auth_base_url",   // path → flat key
            ["sa:scope:api:auth:token_ttl"] = "auth_token_ttl",
        },
    },
});
```

Left is the path C# reads, right is the name the value actually lives under. After the pass both keys return the same value, and the flat key does not disappear:

```csharp
app.Configuration["sa:scope:api:auth:base_url"]; // → "https://php.example.com"
app.Configuration["auth_base_url"];               // → "https://php.example.com"
```

Default behaviour:

- an empty or missing alias value does not touch the canonical path — the lower-priority source answers for it;
- a non-empty flat value is written into the path (`CanonicalValueWins = true` reverses that priority);
- the alias applies to the **assembled** configuration, so the flat key and the path may live in different sources;
- keys are compared case-insensitively, and `__` in the mapping is read as `:`.

| I want | Setting |
|--------|---------|
| Link a flat key to a nested path | `KeyAliases["path"] = "flat_key"` |
| The flat key wins | default |
| The nested path wins | `CanonicalValueWins = true` |
| No value | the path is untouched, the lower-priority source answers |

Registration order, `FinalizeSaConfiguration()` and edge cases — in [Aliases: full rules](#aliases-full-rules).

## Transforms and targeted corrections

The pass already rewrites two things by itself: `{{secret}}` placeholders and key aliases. Anything else is a **transform** — a step that receives the assembled configuration and returns the keys it wants to change. Most needs are a per-key correction of a value:

```csharp
using Sa.Configuration;

builder.Configuration.AddSaConfigurationValueTransform(rules => rules
    .Add("s3_url",  value => value?.Trim())                        // "  https://s3  " → "https://s3"
    .Add("timeout", value => value is null ? null : $"{value}s")); // "30" → "30s"
```

A rule runs only for a key that exists in the layer it runs over and only reports an actual change, so nothing is copied or shadowed: an untouched key keeps reading its source, and a key a client does not own keeps reading the core — its rule is not run a second time over the already transformed core value.

When the rule needs the key or the layer — for diagnostics or per-client behaviour — use the context overload:

```csharp
builder.Configuration.AddSaConfigurationValueTransform(rules => rules
    .Add("timeout", (context, value) =>
        context.IsCoreFallback ? value : value is null ? null : $"{value}s"));
```

`ValueTransformContext.ClientId` is `null` for the root configuration and the client id for a client overlay. `IsCoreFallback` is `true` when an earlier transform derived the value in the overlay from the core (an alias); the simple overload skips such values, while the context overload receives them and decides. A key that merely falls back to the core is never passed to a rule, because it is not among the overlay's own values. Transforms apply to overlays built from provider rows; a source attached with `AttachAsync` is used as-is.

To add a key, expand one key into several, or keep state between loads, use `AddSaConfigurationTransform` — with a lambda returning pairs or with a class implementing `ISaConfigurationTransform`. Transforms run after placeholders and aliases, in registration order.

Ordering, the three forms and client behaviour — in [Transforms: full rules](#transforms-full-rules).

## Aliases: full rules

**Several registrations.** `AddSaConfiguration` can be called more than once — the calls accumulate:

```csharp
builder.Configuration
    .AddSaConfiguration(new SecretOptions { KeyAliases = { ["sa:…:base_url"] = "auth_base_url" } })
    .AddSaConfiguration(new SecretOptions { KeyAliases = { ["sa:…:token_ttl"] = "auth_token_ttl" } });
```

- each call **appends** its `KeyAliases` to one shared map; if a canonical key is declared twice, the **last** call wins;
- secret options (`FileName`, `LoadDotEnv`, `Encryption`, `Args`) also come from the **last** call;
- exactly **one** pass and **one** command-line source are registered, so secrets are read once — on the first `Build()` (registration itself does not touch files);
- `CanonicalValueWins` is one flag for the whole map, also taken from the last call.

**Order.** The pass writes derived values and therefore overrides every source registered **before** it. A source added **after** the last `AddSaConfiguration` is a normal provider: for its keys it overrides the alias. When sources are registered later, call `FinalizeSaConfiguration()` as the last step:

```csharp
builder.Configuration
    .AddSaPostgreSqlConfiguration(...)   // a source with canonical keys
    .AddSaConfiguration(...)             // aliases
    .FinalizeSaConfiguration();          // the pass moves to the end
```

**Where the value is looked up.** The alias applies to the assembled configuration built from **all** sources, so the flat key and the canonical path may live in different places: `auth_base_url` in PostgreSQL, `sa:scope:api:auth:base_url` in `appsettings.json`. The alias joins them.

**Who overrides whom.**

- by default a non-empty flat value is written into the canonical path;
- with `CanonicalValueWins = true` the canonical value has priority, and the alias fills the path only when it is empty:

```csharp
builder.Configuration.AddSaConfiguration(new SecretOptions
{
    KeyAliases = new KeyAliasOptions
    {
        KeyAliases = { ["sa:scope:api:auth:base_url"] = "auth_base_url" },
        CanonicalValueWins = true,
    },
});
```

- when the alias is empty or missing, the canonical path is untouched: it keeps its value or stays missing, and the lower-priority source answers for it.

**Small print.**

- case does not matter: `Auth_Base_Url` and `auth_base_url` are the same;
- `__` = `:`: `sa__scope__api__auth__base_url` is equivalent to `sa:scope:api:auth:base_url`;
- an empty key or empty string in the mapping is a startup error (such an alias could never match);
- an empty mapping changes nothing;
- `Reload()` recomputes the pass: a key that disappeared from a source or from the mapping stops being served.

## Transforms: full rules

**Three forms.** The same step can be a per-key correction, a lambda returning pairs, or a class:

```csharp
// 1. Per-key rules: one value in, one value out.
builder.Configuration.AddSaConfigurationValueTransform(rules => rules
    .Add("s3_url",  value => value?.Trim())
    .Add("timeout", value => value is null ? null : $"{value}s"));

// 2. Lambda returning pairs: add a key or expand one key into several.
builder.Configuration.AddSaConfigurationTransform(view =>
    view.TryGetValue("key1", out string? raw) && raw is not null
        ? raw.Split(',', StringSplitOptions.TrimEntries)
             .Select((item, index) => new KeyValuePair<string, string?>($"key1:{index}", item))
        : []);

// 3. Class: anything stateful.
public sealed class StripPrefixTransform(string prefix) : ISaConfigurationTransform
{
    public IEnumerable<KeyValuePair<string, string?>> Apply(ISaConfigurationView configuration)
        => configuration.Values
            .Where(c => c.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(c => new KeyValuePair<string, string?>(c.Key[prefix.Length..], c.Value));
}

builder.Configuration.AddSaConfigurationTransform(new StripPrefixTransform("legacy:"));
```

**Rules.** `AddSaConfigurationValueTransform` takes a callback that registers `key → map` rules; the key is matched in the canonical `:` spelling, so `sa__pg__host` and `sa:pg:host` are one rule, and registering the same key twice keeps the last rule.

- a rule runs only for a key present in the layer, so it never adds a key; in a client overlay the simple overload runs for the client's own rows — a core-owned key is left to the core pass;
- the context overload also receives values an earlier transform derived from the core fallback (an alias), with `ValueTransformContext.IsCoreFallback` set; a key that only falls back to the core is not offered to either overload; `ClientId` is `null` for the root and the client id for an overlay;
- returning the received value is not a change: the key is not written to the pass and keeps reading its source;
- returning `null` blanks the key — `null` in the core, `string.Empty` for a client's own key, the same rule a class transform's `null` follows;
- the rules of one registration are applied as one step: they do not see each other's output, but they do see earlier transforms' output.

**Only changed keys.** A transform must return **only** the keys it changes. Returning a copy of the whole configuration would shadow every other provider, including the built-in transforms and any source registered after the pass.

**Order.** Transforms run after the built-in ones (placeholders, then aliases) in registration order, each seeing the previous step's output. This does not depend on where `AddSaConfigurationTransform` sits relative to `AddSaConfiguration`, because the built-in steps are rebuilt for every load. `Reload()` recomputes the whole chain.

**Client overlays.** The same chain runs over every overlay built from provider rows, with the client's own rows first and the core as a fallback. An alias derived from a core value is a core fallback, not an overlay value: it is not written into the overlay and the simple per-key overload does not rewrite it. A key the client does not own therefore keeps following the core instead of freezing a copy of it; the context overload sees the value only when an earlier transform derived it from the core (an alias), and a key that merely falls back to the core is not passed to a rule at all. A source attached with `AttachAsync` is not run through the chain.
