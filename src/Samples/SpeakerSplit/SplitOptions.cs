using System.Globalization;

namespace SpeakerSplit;

internal sealed record SplitOptions(string Input, string Models, string Output, string? Cache, int Threads, bool Stats)
{
    public const string Help = """
        SpeakerSplit <input.mp3|mono.wav> [model-directory] <output-directory> [options]

          --threads N   ONNX intra-op threads, 1..ProcessorCount (default up to 2)
          --cache DIR   Reuse model outputs in a private directory (includes audio)
          --stats       Report elapsed time, managed allocations and peak working set
          -h, --help    Show this help

        Uses local weights from the sample's models/ directory by default.
        A fourth positional argument is also accepted as the cache directory.
        Creates speaker-1.wav and speaker-2.wav without overwriting existing files.
        """;

    public static SplitOptions? Parse(string[] args)
    {
        if (args.Length < 2 || args[1].StartsWith('-')) return null;
        bool custom = args.Length >= 3 && !args[2].StartsWith('-');
        int output = custom ? 2 : 1;
        int? threads = null;
        string? cache = null;
        bool stats = false;
        for (int i = output + 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--stats" when !stats:
                    stats = true;
                    break;
                case "--threads" when threads == null && i + 1 < args.Length:
                    if (!int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out int n)
                        || n < 1 || n > Environment.ProcessorCount)
                    {
                        return null;
                    }
                    threads = n;
                    break;
                case "--cache" when cache == null && i + 1 < args.Length:
                    cache = args[++i];
                    break;
                default:
                    if (i != 3 || args[i].StartsWith('-')) return null;
                    cache = args[i];
                    break;
            }
        }
        if (cache != null && (string.IsNullOrWhiteSpace(cache) || cache.StartsWith('-'))) return null;
        string models = custom ? args[1] : DefaultModels();
        return new(args[0], models, args[output], cache, threads ?? CpuModel.DefaultThreads, stats);
    }

    private static string DefaultModels()
    {
        // Repository builds live in src/artifacts/bin/<project>/<configuration>.
        // A standalone deployment keeps models beside the executable.
        string project = Path.GetFullPath("../../../../Samples/SpeakerSplit", AppContext.BaseDirectory);
        return Path.Combine(File.Exists(Path.Combine(project, "SpeakerSplit.csproj"))
            ? project : AppContext.BaseDirectory, "models");
    }
}
