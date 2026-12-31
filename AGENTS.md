# AGENTS.md — Sa

Compact guidance for OpenCode. The root `README.md` / `README-ru.md` are the human-facing map of the libraries; the API-level docs are each `src/Libraries/[<Group>/]<Lib>/Readme.md`. Agent skills live only in `.opencode/skills/` (git-ignored).

## What this is
A monorepo of independent **Native AOT-compatible** .NET libraries (`Sa.*`) for distributed-systems infrastructure. Not a single app — each package builds/packs/publishes on its own.

- Root solution: `src/Sa.slnx` (XML `.slnx`, not `.sln`).
- `src/Libraries/` holds 19 projects: **18 packable packages** grouped by domain in `Configuration/`, `Data/`, `Hybrid/`, `Media/`, `Misc/`, `Outbox/`, plus the shared-source base `Sa` (not packed). The packaging list itself is `PROJECTS` in `build-sh/tasks.sh`.
- `src/Samples/` — 10 runnable examples; `src/Tests/` — 21 test projects + 3 fixture projects; `src/Benchmarks/` — 2 benchmark projects. Shared props/config files stay directly in `src/` (MSBuild/NuGet discover them by walking up from each project).
- Install **.NET SDK 11.0.100** (or a newer patch in the same feature band) and **SDK 10.0.404** as in CI. Libraries, samples and benchmarks target `net10.0`. Tests and fixtures target both `net10.0` and `net11.0`. The MTP runner executes both by default.
- **Central Package Management**: all versions live in `src/Directory.Packages.props`. In a `.csproj`, add `<PackageReference Include="X" />` with **no `<Version/>`**.

## Source file conventions
- Match project-owned C# folders to namespace segments below the project root namespace, including casing. Root namespace types belong at the project root. Preserve public namespaces when moving files. Exclude generated code and shared MSBuild-linked sources.

- **Human approval required for unsafe compilation.** Never enable `AllowUnsafeBlocks` without explicit prior human approval for the specific change. This includes project files, imported MSBuild properties, command-line overrides and equivalent compiler switches such as `/unsafe`, even for generated code. Keep it disabled by default. If required, explain why, identify the affected projects and request approval before enabling it.
- Always put `CancellationToken` last in C# method signatures (CA1068), including private and internal helpers and async iterators. Put flags, options and progress before it. Keep required tokens required and pass explicit defaults for preceding arguments where needed.
- Text files are UTF-8 **without a BOM** and use **LF** line endings. `.editorconfig` (`charset = utf-8`, `end_of_line = lf`) and `.gitattributes` (`* text=auto eol=lf` plus per-extension rules) enforce this — do not commit CRLF or a BOM (a BOM breaks shell shebangs).
- The **root** `.editorconfig` is the only one: a nested `*.editorconfig` sets its own `root = true` and silently overrides every rule above it. Do not add one.
- C# style rules live in that same file and are enforced in the build (`EnforceCodeStyleInBuild` + `TreatWarningsAsErrors`). Private fields are `_camelCase` (static ones PascalCase), interfaces `I*`, type parameters `T*`. `dotnet format src/Sa.slnx --no-restore --verify-no-changes` must stay green.

## Public API tracking
- Every library carries `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt` (`Microsoft.CodeAnalysis.PublicApiAnalyzers`). A new or changed public member is **RS0016** until its signature is added to `PublicAPI.Unshipped.txt`; a removed one is **RS0017**.
- The shipped list is the released surface: when a version is published, move its `Unshipped` entries into `Shipped` — `./build-sh/do-release.sh api` does it, and it is not a copy: a `*REMOVED*` entry deletes the matching shipped line (copying it verbatim fails the build with RS0024).
- `Version` is **0.22.0** in `src/Libraries/Directory.Build.props`, and `PackageValidationBaselineVersion` pins the last published release (**0.21.0**) until the release is out. Bump both together when a release goes out, so a breaking change then fails `dotnet pack` (`EnablePackageValidation`).
- An intentional break inside a `0.x` minor bump is recorded per project in `CompatibilitySuppressions.xml` (generated with `dotnet pack -p:ApiCompatGenerateSuppressionFile=true`, committed with a comment saying why) instead of unpinning the baseline, so everything else stays guarded. The file is dropped again when the baseline is pinned to that release: against itself the recorded removals no longer exist, and ApiCompat fails the pack on unnecessary suppressions.

## Static analysis (Sonar)
- `SonarAnalyzer.CSharp` is referenced from **`src/Libraries/Directory.Build.props` only** (`PrivateAssets=All`). Tests, samples and benchmarks are not analyzed — they use patterns a library profile should not police — and the analyzer never flows into a consumer's build or the package metadata (`dotnet pack` produces no Sonar dependency).
- The profile is **`src/Libraries/.globalconfig`**: a Roslyn *global* analyzer config, auto-discovered from the directories above each compiled file, not an `.editorconfig` (keep the exact file name; do not fold it into the root `.editorconfig`, whose per-ID keys would take precedence). It sets `is_global = true`, pins **every** Sonar rule ID to `none`, and re-enables a short allowlist as `warning`. Enabling a rule means editing that file; rules shipped by a newer analyzer version stay off until the review adds them, so a package bump cannot fail CI by itself.
- Category bulk config (`dotnet_analyzer_diagnostic.category-*.severity`) had no effect in `dotnet build` on SDK 10.0.404 (verified with both CA and Sonar rules, any casing). The unqualified `dotnet_analyzer_diagnostic.severity = none` does work, but it would also switch off every CA/IDE rule in the project, which is why the allowlist is per-ID.
- The allowlist also includes **S107** (more than 7 parameters), **S3776** (cognitive complexity above 15) and **S4457** (parameter validation inside an `async` method): each one was enabled only after the existing code was refactored to pass it, and each is enforced as a `warning` like the rest. Adding a helper that takes eight parameters, or an `async` method that validates its arguments in the body, therefore fails the build. The S4457 pattern is a non-async public wrapper with the checks plus a private `XxxCoreAsync`; the S107 pattern is a small state/argument object instead of a long positional list.
- A second group covers unused and dead members: **S1144** (unused private type/member), **S1172** (unused parameter), **S1450** (field only used as a local), **S1481** (unused local), **S1854** (unused assignment) and **S4487** (unread private field). They overlap `IDE0051`/`IDE0052`/`IDE0059`/`CA1822` on purpose — the Sonar family also reaches parameters and local-only fields that the IDE rules skip — and the current code passes all six.
- A third group guards future code instead of fixing today's: **S3168** (`async void`), **S2222** (locks released on every path), **S2259** (null dereference), **S2583/S2589** (unreachable and always-true conditions), **S4275** (accessor touches the wrong field), **S3897/S1206** (`Equals` ↔ `GetHashCode` ↔ `IEquatable<T>`), **S3260** (seal non-derived private classes), **S1244** (float equality), **S3878** (array allocated for a `params` argument), **S6354/S6580** (testable time and format providers), **S4462** (blocking call on an async method) and the cleanliness set **S1066/S1104/S1118/S1123/S1125/S1126/S2292/S2386/S2933/S3626**. All of them report zero hits on the current code — they were picked from a full sweep of the 484 rule IDs the analyzer ships, so the choice is measured, not guessed.
- **S4462 is the one rule with exceptions.** Nine call sites block on purpose because the surrounding contract is synchronous and has no `await` to hand back — `IConfigurationProvider.Load()`, `SaConfigurationRuntime.ReloadDynamic()`, `TempFolder.CreateSubfolder()`, `IJobErrorHandler.HandleError()`, `JobScheduler.Stop()` and the work-queue `Shutdown()`/`Dispose()` single-flight waits. Each carries a one-line `#pragma warning disable S4462` with the reason; adding a *new* blocking call without such a note fails the build.
- License: the package is under the **Sonar Source-Available License v1.0**, not an OSI license. Use is free for a "Non-competitive Purpose", a defined term that also excludes using AI tooling to ingest/interpret/analyse the Program's data. Re-read `licenses/LICENSE.txt` before adding it to another repository.

## Commands

| Goal | Command |
|------|---------|
| Build solution | `dotnet build src/Sa.slnx -c Release`  ·  or `./build-sh/do-build.sh` (clean+restore+build) |
| Run **one** test project | `dotnet run --project src/Tests/<Name> -f net10.0`  |
| Check formatting | `dotnet format src/Sa.slnx --no-restore --verify-no-changes` |
| Run **all** tests | `dotnet test --max-parallel-test-modules 2 --solution src/Sa.slnx --no-build --no-restore` (any cwd)  ·  or `./build-sh/do-test.sh` (builds first, then caps parallelism) |
| **Full gate** (all tests, as CI sees them) | `dotnet build src/Sa.slnx -c Debug --no-restore` **then** the all-tests command above — the build configuration and the run must match, see *The full gate must build the configuration it tests* |
| Release the family | `./build-sh/do-release.sh status` → `prepare` → `commit --tag` → `publish` → `pin` — each step refuses to run out of order, `--dry-run` prints the commands. See `build-sh/readme.md` |
| Skip local-infra suites | `test_ci()` in `build-sh/tasks.sh` runs `dotnet test ... --filter "Category!=Local"`. It has **no** entry-point script and the GitHub workflow does not use it (CI runs the full suite); 4 test files carry `[Trait("Category", "Local")]`, all in `Sa.Configuration.PostgreSqlTests`. |

Build/test helpers live in **`build-sh/`** (POSIX bash, `tasks.sh` holds the shared functions). Entry points: `do-build.sh`, `do-test.sh`, `do-package.sh`, `do-release.sh`, `do-package-check.sh`, `do-push-local.sh`, `do-push-prod.sh`, `do-push-prod-ex.sh`, `do-docker-images.sh`, `do-docker-bypass.sh`, `do-secrets.sh`, `do-fix-max-path-linux.sh`.

### `global.json` lives at the repository root
`global.json` sets `"test": { "runner": "Microsoft.Testing.Platform" }`. It used to live in `src/`, which meant `dotnet test` only picked up the MTP driver when the current directory was `src/` or below; a run from the repo root failed with:

```
error: Testing with VSTest target is no longer supported by Microsoft.Testing.Platform on .NET 10 SDK and later...
```

It now sits at the repository root, so it is discovered from any directory inside the repo. `dotnet` walks up from the current directory, so both shapes work:

- From repo root: `dotnet test --project src/Tests/<Name> -c Release --no-build --no-restore` ✅
- From `src/`: `dotnet test --project Tests/<Name> -c Release --no-build --no-restore` ✅
- `dotnet run --project src/Tests/<Name> -f net10.0` ✅ (use -f net11.0 for .NET 11)
- `./build-sh/do-test.sh` still `cd`s into `src/` before `dotnet test`; that is harmless.

⚠️ `src/Tests/global.json` is a leftover **identical copy** of the root file: it only ever applies when the working directory is inside `src/Tests`. Keep the two in sync, or delete the stray one — do not let them diverge, because the copy silently wins there.

MTP CLI args go after `--`: simple filters `-class "FQN"`, `-method "FQN.Type.Method"`, `-namespace "name"`, `-displayName "name"`, `-trait "name=value"` (append `-` to exclude, e.g. `-class-`; wildcard `*` at start/end of the value OK). Repeating one filter type = OR, mixing different types = AND; you cannot mix simple and query filtering. Query filter: `-filter "/assembly/namespace/class/method[trait=value]"` (xunit query filter language). `-list <option>` lists tests/assembly info; `--help` shows the full list. Non-zero exit code on failure.

### ⚠️ Test load is capped on purpose — do not "optimize" it away
Every integration test class gets its own Testcontainers PostgreSQL (and SeaweedFS for the S3 suites), so the *unlimited* default is a dozen-plus live databases inside a single assembly and 21 assemblies' worth across the solution. On a 16 GB dev box that exhausts RAM, and the Testcontainers assemblies start failing with resource errors that look like product bugs.

Two independent caps, one per level:

| Level | Mechanism | Where |
|---|---|---|
| Within an assembly | xUnit `maxParallelThreads: 2` — caps concurrently running test *collections* (one collection per class) | `src/Tests/xunit.runner.json`, copied to every test output by `src/Tests/Directory.Build.props` |
| Across assemblies | `dotnet test --max-parallel-test-modules 2` | `build-sh/tasks.sh` → `test_run()`; override per machine with `SA_TEST_PARALLELISM=6 ./build-sh/do-test.sh` |

Raise both on CI / beefier machines. `--max-parallel-test-modules` is only honoured while `dotnet test` stays on the MTP driver, and several ordinary-looking things quietly knock the invocation off that path — most of them die with `MSBUILD : error MSB1001: Unknown switch` once the switch is no longer consumed in leading position:

- **`--solution` must come after it.** Argument order is significant; the switch is consumed only in leading position.
- **No implicit restore.** `--no-restore` is required — otherwise `dotnet test` appends `-restore`. Combined with `--no-build` this keeps NuGet off the critical path entirely, which also avoids a restore stalling behind a proxy.
- **Verbosity: `-v n` is fine for a single-project run; keep it out of the capped run.**
  - ✅ `dotnet test --project Tests/<Name> -c Release --no-build --no-restore -v n`
    stays on the MTP driver and prints the MTP summary (this is the CI shape on the Windows leg).
    A failing test is named with its exception and stack, so a failure on an opaque runner is attributable.
    (With `-v` present the CLI rejects a *bare directory* target — `error: Specifying a directory for 'dotnet test' should be via '--project' or '--solution'` — which is why the target is explicit here.)
  - ❌ `dotnet test --max-parallel-test-modules N --solution Sa.slnx ... -v n`
    is SDK-dependent. On 10.0.112 it rerouted the CLI to the MSBuild driver and died with `MSB1001`; on 10.0.403 (the SDK used when this was verified) the same command starts on the MTP driver with the module cap apparently applied. Verified 2026-11-18. Either way `test_run()` and both CI legs pass no `-v` — `-v n` stays reserved for the single-project shape above.
  - ⚠️ `--logger "console;verbosity=detailed"` is VSTest-only. On MTP it produces
    `Zero tests ran` and exit code 5 (invalid command-line arguments, per the MTP exit-code table).
    There is no VSTest-style logger for MTP — the runner's own console output already names each
    failing test with exception and stack.
- **No `--filter`.** It becomes the MSBuild property `VSTestTestCaseFilter`, with the same effect. That is why `test_ci()` passes `--filter` and no module cap. `testconfig.json` (`commandLineOptions`) is not an escape hatch here — the SDK's MTP build rejects `--config-file`.
- **`MSBUILDDISABLENODEREUSE=1` when a build ran earlier in the same session.** A warm MSBuild worker node swallows the switch even when the command line is correct — the symptom is identical `MSB1001` on an invocation that worked moments before. `test_run()` sets it.

`test_run()` therefore splits the work explicitly: `dotnet build --no-restore`, then `MSBUILDDISABLENODEREUSE=1 dotnet test --no-build --no-restore --max-parallel-test-modules N`. It restores first only when `.packages` (repository root) is missing, so a warm checkout never touches the network. If a new package version lands in `src/Directory.Packages.props`, the build fails with a NuGet "run a restore" error — run `./build-sh/do-build.sh`. The CI workflow already uses the same restore-then-`--no-restore`-build split.

### ⚠️ Exit code 8 = "a module discovered no tests" — and why the fixtures must stay out of discovery
On SDK 10.0.112 a full `dotnet test --solution Sa.slnx` used to end with `Test run summary: Failed!`, `error: 3`, exit code 8 (MTP: "the session discovered no tests") although **every** real test assembly reported `passed` and the summary's `failed:` was 0. Cause: the three fixture projects under `src/Tests/Fixtures/` (`Sa.Fixture`, `Sa.Data.PostgreSql.Fixture`, `Sa.Data.S3.Fixture`) were discovered as test modules and each reported `Zero tests ran`. Fixed by `<IsTestingPlatformApplication>false</IsTestingPlatformApplication>` (and `<IsTestProject>false</IsTestProject>`) in `src/Tests/Fixtures/Directory.Build.props` — fixtures are referenced *by* test projects, they are not test modules themselves. Do not drop that property, and do not "fix" the symptom with `TESTINGPLATFORM_EXITCODE_IGNORE=8` in CI: that would also swallow an empty *real* test assembly, i.e. a whole suite silently not running. If exit 8 ever reappears, look for a project that has no tests but is still being discovered. (The .NET 11 SDK no longer fails the whole run for a single empty module.)

### ⚠️ The full gate must build the configuration it tests
`dotnet test` defaults to **Debug**, and with `--no-build` it runs whatever binaries already sit in `src/artifacts/bin/<project>/debug_<tfm>`. A fix verified with `dotnet build -c Release` or `dotnet run -c Release --no-build` is therefore **not** in the bits the gate runs: it re-runs the old code, the same test fails on the same line, and the failure reads like a flaky test while it is a stale binary. A WorkQueue fix looked flaky for two consecutive full-suite runs this way before the Debug rebuild.

Gate recipe — build and test the same configuration:

```bash
dotnet build src/Sa.slnx -c Debug --no-restore
MSBUILDDISABLENODEREUSE=1 dotnet test --max-parallel-test-modules 2 --solution src/Sa.slnx --no-build --no-restore
```

`-c Release` is equally fine as long as **both** commands use it (the runner then looks under `artifacts/bin/<project>/release_<tfm>`). A green gate ends with `exit=0` and `failed: 0`; exit code 2 means test failures. A few skips are normal and by design: `Sa.Data.TempFolderTests.CleanupTests.Cleanup_PrefixMatch_FollowsThePlatformCaseRule` (`Assert.Skip` off Windows), plus `Assert.Skip` guards for symlinks and FFmpeg codec probes on platforms that lack them.

## MSBuild structure
- Settings live in a `Directory.Build.props` hierarchy; projects do **not** import shared `.props` files manually:
  - `src/Directory.Build.props` — universal: `net10.0`, `ImplicitUsings`, `Nullable`, analyzers (`AnalysisMode=Recommended`) with `TreatWarningsAsErrors=true`, repo metadata, `ArtifactsPath=src/artifacts`, `IsPackable=false`, CI-only `ContinuousIntegrationBuild`.
    A warning is a build failure everywhere (libraries, tests, samples, benchmarks). Deliberate exceptions must be narrow and documented: a scoped `#pragma`/`SuppressMessage` with a written justification, or a `NoWarn` entry in `src/Tests/Directory.Build.props` for a rule that targets shipped API shape rather than test code.
  - `src/Libraries/Directory.Build.props` — libraries: `IsPackable=true`, shared `<Version>` (`0.22.0`), `IsAotCompatible=true` (not `PublishAot`), `EnableConfigurationBindingGenerator=true`, `TrimmerSingleWarn=false`, `VerifyReferenceTrimCompatibility`/`VerifyReferenceAotCompatibility`, `GenerateDocumentationFile=true` (XML docs ship in the package), SourceLink + snupkg, package validation with `PackageValidationBaselineVersion`, per-package `Readme.md` + shared `icon.png` packed, shared refs (Logging.Abstractions, DI.Abstractions, PublicApiAnalyzers, SourceLink). Set `<Description>` and `<PackageTags>` (and an optional per-project `<Version>`) in a library `.csproj`.
  - `src/Libraries/Directory.Build.targets` — packs each library's own `Readme.md` (must be a *targets* file: the SDK's default `None` glob exists only after the props are imported, so an `Update` there would match nothing).
  - `src/Tests/Directory.Build.props` — test host: `OutputType=Exe`, `IsTestProject=true`, `xunit.v3`, MTP, `xunit.runner.json` copy, global `using Xunit`, documented `NoWarn` list for test-only code.
  - `src/Tests/Fixtures/Directory.Build.props` — `IsTestProject=false` + `IsTestingPlatformApplication=false` for fixture projects.
  - `src/Samples/Directory.Build.props` / `src/Benchmarks/Directory.Build.props` — executable, non-packable, not test modules. Most sample `.csproj` files additionally set `PublishAot=true`.
- Nested `Directory.Build.props` files must import the parent explicitly via `$([MSBuild]::GetPathOfFileAbove(...))` — MSBuild only auto-imports the nearest one.
- Central Package Management: `src/Directory.Packages.props` holds shared versions (`MicrosoftExtensionsVersion` property for the family), `src/Tests/Directory.Packages.props` imports it and adds test-only packages. `CentralPackageVersionOverrideEnabled=false` — do not use `VersionOverride`; add/change the version centrally.
- `GeneratePackageOnBuild` is **off**: `dotnet build` never produces `.nupkg`. Packaging happens only through `./build-sh/do-package.sh` → `dotnet pack` (18 `.nupkg` + 18 `.snupkg` into `dist/`).

### ⚠️ Shared source is *linked*, not referenced
`src/Libraries/Sa/Classes/*.cs` and `src/Libraries/Sa/Extensions/*.cs` are pulled into 10 packages via `<Compile Include="..\..\Sa\...cs" Link="..." />` — Sa.Configuration, Sa.Data.PostgreSql, Sa.Data.TempFolder, Sa.HybridFileStorage.Postgres, Sa.HybridFileStorage.S3, Sa.Partitional.PostgreSql, Sa.Schedule, Sa.Outbox, Sa.Outbox.PostgreSql, Sa.Outbox.Redis. Consequences:
- Editing a shared file in `src/Libraries/Sa/` changes code compiled into **several packages at once** — rebuild/retest the affected consumers.
- A new shared type must be **link-`Include`d into each consuming project** or it won't be visible there (it is *not* a normal project reference).
- Don't also glob/`Compile` the same file directly, or you'll get duplicate-type errors.

`Sa.Media.Onnx` also links the shared speaker source files, `WaveSpool.cs` and `MediaRegistration.cs` from `Sa.Media`. Test both projects after changing them.

Dependency graph (who references whom): `Sa.Media.Onnx` → `Sa.Media`; `Sa.Utils.WorkQueue` → `Sa.Schedule` → `Sa.Outbox` → `Sa.Outbox.PostgreSql`; `Sa.Partitional.PostgreSql` → `Sa.Schedule` + `Sa.Data.PostgreSql`; `Sa.HybridFileStorage.S3` → `Sa.Data.S3` + base.

## Skills and tooling
- Skills live in `.opencode/skills/<name>/SKILL.md` and are **git-ignored**. The local `dotnet-conventions` skill covers unsafe compilation, C# parameter order and cancellation. The four upstream skills are `grilling`, `grill-me`, `grill-with-docs`, `domain-modeling`, vendored from <https://github.com/mattpocock/skills> (MIT, upstream commit and local deltas pinned in `.opencode/skills/_upstream.md`). There is no `xunit3`/migration skill here — use the official xUnit v3 docs instead.
- `grill-me` / `grill-with-docs` are explicit-invocation only (`permission.skill.* = "ask"` in `opencode.jsonc`); `grilling` / `domain-modeling` stay auto-invocable.
- `/grill-me` interviews about an idea and writes nothing; `/grill-with-docs` does the same and records terms in `GLOSSARY.md`. The repository keeps no `docs/`, `specs/` or ADR folder — decisions live in commit messages and the glossary. `grill-with-docs` needs Build mode — it writes files.
- `.opencode/skills` and `.secrets/` are git-ignored. `opencode.jsonc` also wires a local **postgres MCP server** whose connection string is read from `.secrets/postgres-uri` (local dev database, never the shared/production one).

## Tests

**Local verification by default.** Run only affected local tests. Run the full solution gate,
Docker or external infrastructure suites, model downloads and live tests only when explicitly
requested. The full-gate commands above are for CI and on-demand verification. Leave CI unchanged.

SpeakerSplit model inference uses xUnit `[Fact(Explicit = true)]` and `[Trait("kind", "live")]`.
An ordinary test run must never invoke the download script, even with `SA_SPEAKER_MODELS` set.
For an explicitly requested live run, use this command from the repository root. It runs the
script in `src/Libraries/Media/Sa.Media.Onnx/models` to verify or download weights.

```bash
dotnet run --project src/Tests/SpeakerSplit.Tests -c Release -f net10.0 -- -explicit only -trait "kind=live"
```
- **xUnit v3** on Microsoft.Testing.Platform (test projects are executables). Not classic xUnit: `Assert.Skip(...)` replaces `Skip=`, and the v3 API differs from v2 — check the xUnit v3 docs (or the v3 migration guide) before porting test code.
- Cancellation token comes from **`TestContext.Current.CancellationToken`** (house pattern: a static `TestToken` property on the test class).
- Integration tests use **Testcontainers** (PostgreSQL + SeaweedFS + Redis) via fixtures in `src/Tests/` — **Docker must be running** for those suites. One container per test class, so concurrency is deliberately throttled — see *Test load is capped on purpose* above.
- Images are pulled **once** and then reused from the local daemon; after that the suites need no registry. `./build-sh/do-docker-images.sh {status|pull|save|load}` warms a machine up, and `save`/`load` moves the tars to one without registry access.
- The S3 server image is **SeaweedFS** (`chrislusf/seaweedfs:4.50`), **not MinIO**: `minio/minio` no longer answers anonymous pulls on Docker Hub, and `quay.io/minio/minio` rejects them too. The fixture runs `mini` (master+volume+filer+S3 in one process) on port 8333 with `-s3.autoCreateBucket=false`, so a missing bucket fails like it did on MinIO — see `S3FixtureSettings`.
- If a VPN tunnel owns the default route, pulls crawl. `sudo ./build-sh/do-docker-bypass.sh {on|off|status}` routes the registry and its CDN around the tunnel; see `build-sh/readme.md`.
- `test_ci()` runs `--filter "Category!=Local"`; 4 test files carry `[Trait("Category", "Local")]` (all in `Sa.Configuration.PostgreSqlTests`). Nothing invokes `test_ci()` at the moment — the GitHub workflow runs the full suite on Linux and `Sa.Media.FFmpegTests` on Windows.
- Each lib declares `<InternalsVisibleTo Include="<Name>.Tests" />`, so tests can touch `internal` members.

## Review and refactoring practices (agents)

Work in this order: correctness (cancellation, shutdown/dispose, swallowed failures, one-shot
state, stream ownership, background work), contract consistency (sequential vs parallel, docs vs
thrown exceptions), perf-neutral SOLID/GRASP, then mechanical SRP splits. Review the requested
scope; report uncertain findings instead of rewriting unrelated code.

**Cancellation.** Never swallow caller cancellation — rethrow `OperationCanceledException` with
the caller's token. Sequential and `Parallel.ForEachAsync` paths must behave the same; test the
parallel path (`PerTenantMaxDegreeOfParallelism != 1`). Absorb OCE only for item-local timeouts or
lost locks. Track background work with a CTS + `Task`, cancel it in `StoppingAsync`/`StopAsync`,
and bounded-wait with the host token; no untracked `Task.Run(..., CancellationToken.None)`.

**Dispose.** Do not dispose `SemaphoreSlim`/`ReaderWriterLockSlim`/long-lived CTS under a possible
waiter — use a `_disposed` flag, keep the primitive for the GC, and re-check the flag after
acquiring the gate. Token sources handed to consumers are cancelled, not disposed. Document and
test a changed post-Dispose contract.

**Streams.** Never retry with a stream an earlier attempt may have consumed: rewind seekable
streams to the captured initial `Position`; for non-seekable ones stop the failover after a storage
starts reading. Interceptor vetoes do not consume the stream.

**One-shot state/validation.** Consume a one-shot flag only after success; reset it on a transient
failure so the next call retries. Validate at registration/start (`PeriodicTimer` needs > 0,
`ParallelOptions` needs -1 or > 0), share one source of bounds between builder and `Validate()`,
and validate identifiers/file names before DDL or paths.

**Partial failure.** Per-item isolation means continue, not success: remember the first exception
and rethrow after the loop when the run must fail. A definitive "not found" may beat errors; an
infrastructure failure may not.

**SOLID/perf.** Keep public types as facades with unchanged signatures/docs; move one
responsibility to internal collaborators. For large stateful classes a `partial` split by lifecycle
is acceptable. Do not replace zero-copy `Memory<T>` contracts with lists/tasks, add virtual calls
or allocations to per-message loops, or rebuild SQL templates per call. Cache stable values
(machine name, logger, reloader, keyed provider manager). Public API changes need
`PublicAPI.Unshipped.txt`, a version/baseline decision and `dotnet pack`; internal splits do not.

**Verify/commit.** Add a regression test for every fix (both path-dependent branches). Build and
test only the affected local projects as described under Tests. Check formatting with
`dotnet format <project> --no-restore --verify-no-changes` and pack the affected library
for public/package changes. One logical conventional commit per
change; the body states failure mode, fix and tests; keep SRP splits separate from behavior fixes;
no generated artifacts.

## NuGet / packaging quirks
- `nuget.config` at the repository root sets the global package cache to **`.packages`** (not the default `~/.nuget/packages`) and maps `Sa.*` to a local folder feed `./src/nupkgs` (nuget.org for everything else, and `auditSources` points at nuget.org because a folder feed carries no advisories). Because it sits at the root, restore resolves the same config from any cwd.
