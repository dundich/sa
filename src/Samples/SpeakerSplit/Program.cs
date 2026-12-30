using Microsoft.ML.OnnxRuntime;
using Sa.Media.Speakers;
using SpeakerSplit;
using System.Diagnostics;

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
using var input = await InputAudio.OpenAsync(options.Input, stop.Token);
OrtEnv.Instance().DisableTelemetryEvents();
using CpuModel segmentation = new(options.Models, "segmentation", options.Cache, options.Threads);
using CpuModel embedding = new(options.Models, "embedding", options.Cache, options.Threads);
using CpuModel separation = new(options.Models, "sepformer", options.Cache, options.Threads);
var separator = new TwoSpeakerSeparator(segmentation, embedding, separation);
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
        $"threads={options.Threads} seconds={elapsed.TotalSeconds:F3} allocated_bytes={bytes} peak_working_set_bytes={process.PeakWorkingSet64}"));
}
Console.WriteLine(first);
Console.WriteLine(second);
return 0;
