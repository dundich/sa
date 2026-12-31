using Microsoft.ML.OnnxRuntime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sa.Media.Speakers.Onix;

/// <summary>Lazy CPU session for a single local ONNX waveform model.</summary>
public sealed class CpuModel : ISpeakerModel, IDisposable
{
    private readonly Lazy<InferenceSession> _session;
    private readonly Lazy<string>? _cache;
    private readonly string _path;
    private bool _checked;

    internal static int DefaultThreads => Math.Min(2, Environment.ProcessorCount);

    internal CpuModel(string directory, string name, string? cache, int? threads = null)
        : this(Path.Combine(directory, name + ".onnx"), threads, cache) { }

    /// <summary>Opens the model on first inference. The optional cache stores model results on disk.</summary>
    public CpuModel(string modelPath, int? threads = null, string? cache = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);
        if (threads.HasValue) ArgumentOutOfRangeException.ThrowIfNegativeOrZero(threads.Value, nameof(threads));
        _path = Path.GetFullPath(modelPath);
        if (cache != null)
        {
            _cache = new Lazy<string>(() =>
            {
                using var model = File.OpenRead(_path);
                return Directory.CreateDirectory(Path.Combine(cache, Convert.ToHexString(SHA256.HashData(model)))).FullName;
            });
        }

        // Many calls have no overlap. Do not load SepFormer unless it is needed.
        _session = new Lazy<InferenceSession>(() => Open(_path, threads ?? DefaultThreads));
    }

    private static InferenceSession Open(string path, int threads)
    {
        using SessionOptions options = new()
        {
            IntraOpNumThreads = threads
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.disable_prepacking", "1");
        return new InferenceSession(path, options);
    }

    /// <inheritdoc/>
    public float[] Run(float[] input, CancellationToken cancellationToken)
        => RunBuffered(input, cancellationToken);

    /// <inheritdoc/>
    public float[] RunBuffered(Memory<float> input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Volatile.Read(ref _checked) && !File.Exists(_path))
            throw new FileNotFoundException($"Missing model: {_path}.", _path);
        Volatile.Write(ref _checked, true);
        if (_cache == null) return Infer(input);

        string key = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(input.Span)));
        string path = Path.Combine(_cache.Value, key + ".bin");
        if (File.Exists(path))
        {
            using var cached = File.OpenRead(path);
            if (cached.Length == 0 || cached.Length % sizeof(float) != 0)
                throw new InvalidDataException($"Invalid cached model output: {path}");
            var result = new float[checked((int)(cached.Length / sizeof(float)))];
            cached.ReadExactly(MemoryMarshal.AsBytes(result.AsSpan()));
            return result;
        }

        var output = Infer(input);
        string temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, MemoryMarshal.AsBytes(output.AsSpan()));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return output;
    }

    private float[] Infer(Memory<float> input)
    {
        var session = _session.Value;
        long[] shape = session.InputMetadata.Single().Value.Dimensions.Length == 3
            ? [1, 1, input.Length] : [1, input.Length];
        using var value = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input, shape);
        using RunOptions options = new();
        using var results = session.Run(options, session.InputNames, [value], session.OutputNames);
        return results.Single().GetTensorDataAsSpan<float>().ToArray();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_session.IsValueCreated) _session.Value.Dispose();
    }
}
