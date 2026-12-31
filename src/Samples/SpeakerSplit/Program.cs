using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;
using System.Diagnostics;

const string Help = """
    SpeakerSplit <mono.wav> <output-directory>

    Separates two voices using FFT on the CPU without ONNX or model files.
    Creates speaker-1.wav and speaker-2.wav. Use a new output directory.
    """;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine(Help);
    return 0;
}
if (args.Length != 2)
{
    Console.Error.WriteLine(Help);
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};
string folder = Directory.CreateDirectory(args[1]).FullName;
string first = Path.Combine(folder, "speaker-1.wav");
string second = Path.Combine(folder, "speaker-2.wav");
using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
var separator = provider.GetRequiredService<ISpeakerSeparator>();
long start = Stopwatch.GetTimestamp();
long allocated = GC.GetTotalAllocatedBytes(true);
await separator.SeparateAsync(args[0], first, second, stop.Token);
long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
using var process = Process.GetCurrentProcess();
Console.WriteLine(FormattableString.Invariant(
    $"seconds={Stopwatch.GetElapsedTime(start).TotalSeconds:F3} allocated_bytes={bytes} peak_working_set_bytes={process.PeakWorkingSet64}"));
Console.WriteLine(first);
Console.WriteLine(second);
return 0;
