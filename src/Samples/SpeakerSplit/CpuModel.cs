using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Sa.Media.Speakers;

namespace SpeakerSplit;

internal sealed class CpuModel : ISpeakerModel, IDisposable
{
    private readonly InferenceSession _session;
    private readonly string? _cache;
    private readonly string _name;
    private int _calls;

    public CpuModel(string directory, string name, string? cache)
    {
        _name = name;
        string path = Path.Combine(directory, name + ".onnx");
        if (cache != null)
        {
            using var model = File.OpenRead(path);
            _cache = Directory.CreateDirectory(Path.Combine(cache, Convert.ToHexString(SHA256.HashData(model)))).FullName;
        }

        using SessionOptions options = new() { IntraOpNumThreads = Math.Min(2, Environment.ProcessorCount) };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _session = new InferenceSession(path, options);
    }

    public float[] Run(float[] input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ++_calls;
        if (_name == "sepformer" || _calls % 25 == 0) Console.WriteLine($"{_name} {_calls}");
        if (_cache == null) return Infer(input);

        string key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(input.AsSpan())));
        string path = Path.Combine(_cache, key + ".bin");
        if (File.Exists(path)) return MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(path)).ToArray();

        var output = Infer(input);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temporary, MemoryMarshal.AsBytes(output.AsSpan()));
        File.Move(temporary, path, overwrite: true);
        return output;
    }

    private float[] Infer(float[] input)
    {
        long[] shape = _session.InputMetadata.Single().Value.Dimensions.Length == 3
            ? [1, 1, input.Length] : [1, input.Length];
        using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
        using RunOptions options = new();
        using var results = _session.Run(options, _session.InputNames, [value], _session.OutputNames);
        return results.Single().GetTensorDataAsSpan<float>().ToArray();
    }

    public void Dispose() => _session.Dispose();
}
