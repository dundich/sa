# Configure DI and choose binaries

[← Sa.Media.FFmpeg](Readme.md) · [Русский](Registration-ru.md)

## With DI

`AddSaFFMpeg` registers FFmpeg through the standard `Microsoft.Extensions.Options` pipeline and
returns the `IServiceCollection`, so it composes with the other `Add...` calls. The `configure`
callback receives the `IFFMpegBuilder`: the section comes from `FromConfiguration("…")`, the
options pipeline from `Options(...)` — which gets the `OptionsBuilder<FFMpegOptions>`:

```csharp
builder.Services.AddSaFFMpeg(o => o.Options(ob => ob.Configure(options =>
{
    options.ExecutablePath = @"C:\tools\ffmpeg.exe"; // optional override
    options.WritableDirectory = @"C:\temp\output";
    options.TimeoutSeconds = 300; // 5 minutes
})));

// Usage:
var sp = builder.Services.BuildServiceProvider();
var executor = sp.GetRequiredService<IFFMpegExecutor>();
var probe    = sp.GetRequiredService<IFFProbeExecutor>();
var manip    = sp.GetRequiredService<IPcmS16LeChannelManipulator>();
```

### Pre- and post-initialisation

The pipeline order is fixed — **`Configure` → `PostConfigure` → validation** — so a value
normalised in post-initialisation is what validation sees. `Configure` runs first and receives the
raw values; `PostConfigure` runs after every `Configure` and after the registration's own
normalisation, so anything you add there sees an already-normalised value:

```csharp
builder.Services.AddSaFFMpeg(o => o
    .Options(ob => ob.Configure(options => options.ExecutablePath = @"C:\tools\ffmpeg.exe")
    .PostConfigure(options => options.WritableDirectory ??= Path.GetTempPath())
    .Validate(options => options.TimeoutSeconds is null or >= 5, "TimeoutSeconds must be at least 5.")));
```

The registration's own `PostConfigure` resolves `ExecutablePath` and `WritableDirectory` to full
paths and turns a blank value into "unset". The `Options(...)` actions replay after the section
binding and the registration's own checks, so their `Configure` runs last and their `Validate`
adds to — rather than replaces — the built-in checks.

### Configuration section binding

Pass the section via `FromConfiguration` and the options are bound from `IConfiguration`:

```csharp
builder.Services.AddSaFFMpeg(b => b.FromConfiguration("Ffmpeg"));

// appsettings.json:
// {
//   "Ffmpeg": {
//     "ExecutablePath": "/usr/bin/ffmpeg",
//     "WritableDirectory": "/tmp/output",
//     "TimeoutSeconds": 300
//   }
// }
```

The section binds in a fixed slot **before** the `Options(...)` actions replay, so their
`Configure` has the last word when both are used.

### One registration per collection

`AddSaFFMpeg` owns the unnamed `FFMpegOptions` instance, so a second call throws
`InvalidOperationException` — two registrations would stack both `Configure` callbacks over the
same options and silently merge the settings.

## Settings

### FFMpegOptions

| Property | Type | Description | Default |
|----------|------|-------------|---------|
| `ExecutablePath` | `string?` | Full path to ffmpeg/ffprobe binary | Auto-discovery (bundled → PATH) |
| `WritableDirectory` | `string?` | Default directory for bare output file names (names without a directory part); created if missing | Unset — bare names stay relative to the process working directory |
| `TimeoutSeconds` | `int?` | Operation timeout in seconds | `300` (5 minutes) |

The host checks options with `ValidateOnStart`. The factory also validates explicit `FFMpegOptions`
before creating an executor. The .NET timer supports `TimeoutSeconds` from 0 through 4,294,967.
Zero and `null` select the 300-second default. `WritableDirectory` must not point to a file.
The FFmpeg factory creates the directory if needed.

## Bundled Binaries

FFmpeg builds are packed into the NuGet package and extracted by an MSBuild target into `sa/native/` next to the application at build time. No system FFmpeg installation is required.

**Supported RIDs:** `win-x64`, `linux-x64`. **Payloads shipped in the package:** `win-x64` and `linux-x64` — the two lists are identical on purpose. Any other RID (`win-arm64`, Linux arm64, macOS) resolves to no payload: the build emits a loud warning, and at runtime the library falls back to a system FFmpeg (PATH or `ExecutablePath`).

### Static payload

Both payloads are fully static: `readelf -d sa/native/ffmpeg` has no dynamic section and `ldd` reports *not a dynamic executable*. The libav* libraries, the audio codecs (`libmp3lame`, `libopus`, `libvorbis`/`libvorbisenc`) and libc are all linked in, so nothing has to be installed on the host — `libmp3lame0`/`libopus0`/`libvorbis*` are **not** needed. Because the ELF needs no interpreter, the same Linux binary also runs on musl distributions (`linux-musl-x64` resolves to the `linux-x64` payload).

`build/build-linux.sh` enforces this (`--pkg-config-flags=--static` plus `-static`) and fails the build if a codec library leaks back into the dynamic dependencies:

```bash
readelf -d sa/native/ffmpeg | grep NEEDED   # no output expected
```

⚠️ **No fallback from a broken bundle.** Discovery takes the first *existing* file, so when `sa/native/ffmpeg` is present but cannot run, the system FFmpeg is not tried — fix the bundle or set `FFMpegOptions.ExecutablePath`. The real cause is surfaced: `GetVersionAsync()`, `GetFormatsAsync()` and `GetCodecsAsync()` throw `ProcessExecutionResultException` with the exit code and the ffmpeg stderr tail.

**Discovery order:**
1. `AppContext.BaseDirectory/ffmpeg`
2. `AppContext.BaseDirectory/sa/native/ffmpeg`
3. System `PATH`, plus common install dirs (`Program Files\ffmpeg\bin` on Windows; `/usr/local/bin`, `/usr/bin`, `/bin` on Unix)
