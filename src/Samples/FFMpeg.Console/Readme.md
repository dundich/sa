# FFMpeg.Console

**English** | [Русский](Readme-ru.md)

Minimal console app demonstrating **Sa.Media.FFmpeg** — a wrapper over FFmpeg with bundled binaries
for Windows x64 and Linux, supporting audio conversion, codec checks, and metadata extraction.

```bash
dotnet run --project src/Samples/FFMpeg.Console
```

## Program.cs

```csharp
using Sa.Media.FFmpeg;

Console.WriteLine("Hello, [Sa.Media.FFmpeg]!");
var client = FFmpegClient.Create();
var status = await client.CheckAvailabilityAsync();
if (!status.IsAvailable)
{
    Console.Error.WriteLine(status.FFmpeg.Error ?? status.FFprobe.Error);
    Environment.ExitCode = 1;
    return;
}
Console.WriteLine($"FFmpeg {status.FFmpeg.Version} · FFprobe {status.FFprobe.Version}");
var ffmpeg = client.Encoder;
var codecs = await ffmpeg.GetCodecsAsync();
Console.WriteLine(codecs);

// Resolve the fixture relative to the application.
var dataDir = Path.Combine(AppContext.BaseDirectory, "data");

// The demo MP3 contains damaged frames. Recover playable audio explicitly.
var result = await ffmpeg.ConvertFileAsync(
    Path.Combine(dataDir, "input.mp3"),
    Path.Combine(dataDir, "output.wav"),
    new AudioConversionOptions { Channels = 1, DecodingErrorPolicy = DecodingErrorPolicy.BestEffort });
Console.WriteLine($"{result.OutputPath} · {result.BytesWritten} B · {result.Elapsed}");
var info = await client.Probe.GetAudioInfoAsync(result.OutputPath);
Console.WriteLine($"{info.CodecName} · {info.Channels} ch · {info.SampleRate} Hz · {info.Duration}");
```

> **Why `ProjectReference` and not `PackageReference`.** The sample deliberately references
> `Sa.Media.FFmpeg.csproj`. The local feed `src/nupkgs` is empty in git and `packageSourceMapping`
> in `nuget.config` allows `Sa.*` only from it, so a `PackageReference` breaks
> `dotnet restore src/Sa.slnx` on a fresh clone (NU1101). The packaged path
> (`buildTransitive/Sa.Media.FFmpeg.targets`) is covered by `./build-sh/do-package-check.sh` in CI.

Nothing has to be installed, on Windows x64 or on Linux x64 (musl/Alpine included): the bundled
FFmpeg is fully static — `ldd sa/native/ffmpeg` answers *not a dynamic executable* and
`readelf -d` has no `NEEDED` entries, because the codecs (`libmp3lame`, `libopus`, `libvorbis`)
and libc are linked in.

> ⚠️ There is no "bundle failed → fall back to the system ffmpeg" path: `IFFMpegLocator` takes the
> first *existing* file. A `sa/native/ffmpeg` that exists but cannot run (corrupt payload, `noexec`
> mount, wrong platform) is reported instead of being skipped — `GetVersionAsync()`/`GetCodecsAsync()` throw
> `ProcessExecutionResultException` with ffmpeg's exit code and stderr tail, so the cause is visible
> immediately. To use your own build, set `FFMpegOptions.ExecutablePath`.


wsl build
```
dotnet nuget locals all --clear
dotnet restore -r linux-x64
dotnet build -c Debug -r linux-x64

# dotnet run
```
