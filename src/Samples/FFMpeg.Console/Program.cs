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

// data\ рядом с приложением (CopyToOutputDirectory), а не относительно текущего каталога:
// `dotnet run --project Samples/FFMpeg.Console` из src\ иначе искал бы src\data\input.mp3.
var dataDir = Path.Combine(AppContext.BaseDirectory, "data");

// The bundled demo MP3 contains damaged frames. Recover its playable audio explicitly.
var result = await ffmpeg.ConvertFileAsync(
    Path.Combine(dataDir, "input.mp3"),
    Path.Combine(dataDir, "output.wav"),
    new AudioConversionOptions { Channels = 1, DecodingErrorPolicy = DecodingErrorPolicy.BestEffort });
Console.WriteLine($"{result.OutputPath} · {result.BytesWritten} B · {result.Elapsed}");
var info = await client.Probe.GetAudioInfoAsync(result.OutputPath);
Console.WriteLine($"{info.CodecName} · {info.Channels} ch · {info.SampleRate} Hz · {info.Duration}");
