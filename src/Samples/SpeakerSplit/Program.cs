using Microsoft.ML.OnnxRuntime;
using Sa.Media.Speakers;
using SpeakerSplit;

if (args.Length is < 3 or > 4)
{
    Console.Error.WriteLine("Usage: SpeakerSplit <input.mp3|mono-8k.wav> <model-directory> <output-directory> [cache-directory]");
    return 2;
}

string first = Path.Combine(args[2], "speaker-1.wav");
string second = Path.Combine(args[2], "speaker-2.wav");
Directory.CreateDirectory(args[2]);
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
using var input = await InputAudio.OpenAsync(args[0], stop.Token);
string? cache = args.Length == 4 ? args[3] : null;
OrtEnv.Instance().DisableTelemetryEvents();
using CpuModel segmentation = new(args[1], "segmentation", cache);
using CpuModel embedding = new(args[1], "embedding", cache);
using CpuModel separation = new(args[1], "sepformer", cache);
var separator = new TwoSpeakerSeparator(segmentation, embedding, separation);
await separator.SeparateAsync(input.WavePath, first, second, stop.Token);
Console.WriteLine(first);
Console.WriteLine(second);
return 0;
