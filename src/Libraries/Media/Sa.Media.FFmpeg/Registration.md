# Configure DI and choose binaries

[← Sa.Media.FFmpeg](Readme.md) · [Русский](Registration-ru.md)

## With DI

```csharp
using Microsoft.Extensions.DependencyInjection;
using Sa.Media.FFmpeg;

services.AddSaFFmpeg(b => b.Configure(o =>
{
    o.WritableDirectory = "audio";
    o.TimeoutSeconds = 90;
}));
```

```csharp
public sealed class AudioService(IFFmpegExecutor encoder)
{
    public Task<FileConversionResult> EncodeAsync(string source, CancellationToken ct)
        => encoder.ConvertFileAsync(source, "output.ogg",
            new AudioConversionOptions(AudioOutputFormat.OggOpus),
            overwrite: false, cancellationToken: ct);
}
```

Call `AddSaFFmpeg` once for the default client. With no arguments the defaults work without
`IConfiguration`. For a host with configuration, use the following registration instead.

```csharp
services.AddSaFFmpeg(b => b
    .FromConfiguration("Media:FFmpeg")
    .Configure(o => o.TimeoutSeconds = 60)
    .Options(o => o.Validate(x => x.TimeoutSeconds <= 120, "Limit exceeded")));
```

Bind one nonblank section. Code overrides run after binding regardless of call order.
`Options` exposes the Microsoft options pipeline. Path normalization runs before and after the
builder's post-configuration callbacks. Built-in and custom validators run at host startup
(`ValidateOnStart`) or on first options access. Validation failures raise `OptionsValidationException`.

All client services are singletons and use a settings snapshot. Register custom implementations
before `AddSaFFmpeg` to override the defaults, including `IFFmpegLocator`. The injected
`FFmpegClient` resolves the same encoder, probe and channel services as direct injection.
Joining requires only the encoder. Splitting also resolves the probe.

## Keyed clients

```csharp
services.AddSaFFmpeg();
services.AddKeyedSaFFmpeg("voice", b => b.Configure(o =>
{
    o.MaxConcurrentConversions = 2;
    o.WritableDirectory = "voice";
}));
services.AddKeyedSaFFmpeg("archive", b => b.FromConfiguration("Media:Archive"));
```

```csharp
public sealed class SpeechService([FromKeyedServices("voice")] FFmpegClient client)
{
    public Task<FileConversionResult> EncodeAsync(string input, string output, CancellationToken ct)
        => client.Encoder.ConvertFileAsync(input, output, cancellationToken: ct);
}
```

Resolve explicitly with `provider.GetRequiredKeyedService<FFmpegClient>("voice")`.
The same key selects `IFFmpegExecutor`, `IFFprobeExecutor` and `IPcmS16LeChannelManipulator`.
The default registration is optional. Each nonblank, case-sensitive key is also the options
name for `IOptionsMonitor<FFmpegOptions>.Get(key)`. Duplicate keys raise `InvalidOperationException`.
Register `IConfiguration` when using `FromConfiguration`.

Resolving a client validates and snapshots settings. Later configuration changes do not
affect existing services. Binary discovery remains lazy. Each key has independent limits,
queues and output directory settings. Register a replacement service under the same key
before `AddKeyedSaFFmpeg`. A keyed `IFFmpegLocator` takes precedence over the shared locator.
Publication locks for the same destination still coordinate all clients in the process.

## Without DI

```csharp
var client = FFmpegClient.Create(new FFmpegOptions
{
    ExecutablePath = "/opt/tools/ffmpeg",
    ProbeExecutablePath = "/opt/probe/ffprobe",
    WritableDirectory = "audio",
    TimeoutSeconds = 60
});
```

`Create` copies, normalizes and validates options. Invalid settings raise `ValidationException`.
Explicit executable paths must be existing files. Leave both unset for automatic discovery.
Without `ProbeExecutablePath`, FFprobe is located next to FFmpeg on first use. A failed
lookup can be retried. The configured output directory is created when resolving the encoder
and applies to bare names only. `TimeoutSeconds` accepts 0 through 4,294,967. Zero or null
selects five minutes. Empty paths are treated as unset.

## Availability check

```csharp
FFmpegAvailability status = await client.CheckAvailabilityAsync(TimeSpan.FromSeconds(3), ct);
if (!status.FFmpeg.IsAvailable)
    Console.Error.WriteLine(status.FFmpeg.Error?.Message);
if (!status.FFprobe.IsAvailable)
    Console.Error.WriteLine(status.FFprobe.Error?.Message);
```

Each explicit call runs both tools with `-version` concurrently through the client's queues.
Results are not cached. Each command has a five-second budget by default, including queue wait.
Supply a positive `timeout` up to 4,294,967,294 ms to override it. Queue limits still apply.
Caller cancellation throws `OperationCanceledException` with the original token.

`FFmpeg` and `FFprobe` each return a `ToolAvailability` with `ExecutablePath`, `Version`,
`IsAvailable` and `Error`. Discovery or startup failures, saturation, timeouts and nonzero
exits are reported separately for each tool. Swapped binaries or malformed version banners
produce an `OutputValidationException` in `Error`. Diagnostics may include local paths.
Invalid settings still fail client creation. A successful check does not guarantee codec
support or output file permissions.

## Bundled Binaries

FFmpeg builds are packed into the NuGet package and extracted by an MSBuild target into `sa/native/` next to the application at build time. No system FFmpeg installation is required.

**Supported RIDs:** `win-x64`, `linux-x64`. **Payloads shipped in the package:** `win-x64` and `linux-x64` — the two lists are identical on purpose. Any other RID (`win-arm64`, Linux arm64, macOS) resolves to no payload: the build emits a loud warning, and at runtime the library falls back to a system FFmpeg (PATH or `ExecutablePath`).

### Static payload

Both payloads are fully static: `readelf -d sa/native/ffmpeg` has no dynamic section and `ldd` reports *not a dynamic executable*. The libav* libraries, the audio codecs (`libmp3lame`, `libopus`, `libvorbis`/`libvorbisenc`) and libc are all linked in, so nothing has to be installed on the host — `libmp3lame0`/`libopus0`/`libvorbis*` are **not** needed. Because the ELF needs no interpreter, the same Linux binary also runs on musl distributions (`linux-musl-x64` resolves to the `linux-x64` payload).

`build/build-linux.sh` enforces this (`--pkg-config-flags=--static` plus `-static`) and fails the build if a codec library leaks back into the dynamic dependencies:

```bash
readelf -d sa/native/ffmpeg | grep NEEDED   # no output expected
```

Discovery stops at the first existing file. If it cannot start, expect `ProcessStartException`.
A non-zero exit raises `ProcessExecutionResultException`. Set `ExecutablePath` to override discovery.

**Discovery order:**
1. `AppContext.BaseDirectory/ffmpeg`
2. `AppContext.BaseDirectory/sa/native/ffmpeg`
3. System `PATH`, plus common install dirs (`Program Files\ffmpeg\bin` on Windows; `/usr/local/bin`, `/usr/bin`, `/bin` on Unix)

## Process limits and queues

Reuse one client per workload. The singleton services of each registration share two queues.
Different keys have independent queues. Each call to `FFmpegClient.Create` creates independent limits. The defaults are

```csharp
services.AddSaFFmpeg(b => b.Configure(o =>
{
    o.MaxConcurrentConversions = 4;
    o.MaxConcurrentProbes = 8;
    o.MaxQueuedProcesses = 64;
    o.QueueTimeout = TimeSpan.FromSeconds(30);
}));
```

Both concurrency limits must be positive. FFmpeg and FFprobe each have up to
`MaxQueuedProcesses` waiting commands in addition to active commands. Zero rejects
contention immediately. Raw, file and streaming calls use the same slots for each tool.
A slot covers startup, execution and stream cleanup. Split releases the probe slot before
requesting an encoder slot. Avoid awaiting a nested command from an output callback if
it needs the same saturated queue.

`QueueTimeout` accepts 0 through 2,147,483,647 milliseconds or `Timeout.InfiniteTimeSpan`.
Zero only permits immediate admission. Infinite disables the wait timer. The caller can
always cancel a wait. A full queue raises `ProcessQueueFullException`. A wait that expires
raises `ProcessQueueTimeoutException`. Neither starts the process or consumes the input stream.
The process timer starts after admission. An explicit positive `SplitOptions.Timeout` also
limits the total time across both waits, both processes and waiting to publish.
