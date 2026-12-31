using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.ML.OnnxRuntime;
using Sa.Media.FFmpeg;
using Sa.Media.Speakers;
using SpeakerSplit;
using System.Diagnostics;
using SplitOptions = SpeakerSplit.SplitOptions;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(SplitOptions.Help);
    return 0;
}
var options = SplitOptions.Parse(args);
if (options == null)
{
    Console.Error.WriteLine(SplitOptions.Help);
    return 2;
}

string first = Path.Combine(options.Output, "speaker-1.wav");
string second = Path.Combine(options.Output, "speaker-2.wav");
Directory.CreateDirectory(options.Output);
if (File.Exists(first) || File.Exists(second))
{
    Console.Error.WriteLine("Output file already exists. Choose another directory.");
    return 1;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
OrtEnv.Instance().DisableTelemetryEvents();
using var configuration = new ConfigurationManager();
configuration.SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json", optional: true);
var services = new ServiceCollection();
services.AddSingleton<IConfiguration>(configuration);
services.AddSaFFmpeg(b => b.FromConfiguration("Media:FFmpeg"));
services.Configure<SpeakerOptions>(o => o.ModelsDirectory = SplitOptions.DefaultModels());
services.AddSaSpeakers(b => b
    // The default section is Media:Speakers:Onix. CLI overrides come last.
    .Configure(o =>
    {
        if (options.Models != null) o.ModelsDirectory = options.Models;
        if (options.Threads is int threads) o.Threads = threads;
        if (options.Cache != null) o.CacheDirectory = options.Cache;
    })
    .UseSegmentation((_, o) => new CpuModel(o.ModelsDirectory, "segmentation", o.CacheDirectory, o.Threads))
    .UseEmbedding((_, o) => new CpuModel(o.ModelsDirectory, "embedding", o.CacheDirectory, o.Threads))
    .UseSeparation((_, o) => new CpuModel(o.ModelsDirectory, "sepformer", o.CacheDirectory, o.Threads)));

using var provider = services.BuildServiceProvider();
TwoSpeakerSeparator separator;
try
{
    separator = provider.GetRequiredService<TwoSpeakerSeparator>();
}
catch (OptionsValidationException error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
var settings = provider.GetRequiredService<IOptions<SpeakerOptions>>().Value;
using var input = await InputAudio.OpenAsync(options.Input, provider.GetRequiredService<FFmpegClient>(), stop.Token);
long allocated = options.Stats ? GC.GetTotalAllocatedBytes(precise: true) : 0;
long start = Stopwatch.GetTimestamp();
try
{
    await separator.SeparateAsync(input.WavePath, first, second, stop.Token);
}
catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
if (options.Stats)
{
    var elapsed = Stopwatch.GetElapsedTime(start);
    long bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
    using var process = Process.GetCurrentProcess();
    Console.Error.WriteLine(FormattableString.Invariant(
        $"threads={settings.Threads} seconds={elapsed.TotalSeconds:F3} allocated_bytes={bytes} peak_working_set_bytes={process.PeakWorkingSet64}"));
}
Console.WriteLine(first);
Console.WriteLine(second);
return 0;
