using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sa.Media.Speakers.Onix.Core;

internal static class ModelStream
{
    internal static async IAsyncEnumerable<float[]> Run(ISpeakerModel model, Stream input, int windowSamples,
        int hopSamples, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var window = new float[windowSamples];
        var bytes = new byte[Math.Min(windowSamples, 4096) * sizeof(float)];
        int kept = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int filled = kept;
            while (filled < windowSamples)
            {
                int size = Math.Min(bytes.Length / sizeof(float), windowSamples - filled) * sizeof(float);
                int read = await input.ReadAtLeastAsync(bytes.AsMemory(0, size), size,
                    throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
                if (read % sizeof(float) != 0) throw new InvalidDataException("Incomplete Float32 sample.");
                Decode(bytes.AsSpan(0, read), window.AsSpan(filled));
                filled += read / sizeof(float);
                if (read < size) break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (filled == kept) yield break;
            window.AsSpan(filled).Clear();
            yield return model.InferWindow(window, cancellationToken);
            if (filled < windowSamples) yield break;
            kept = windowSamples - hopSamples;
            window.AsSpan(hopSamples).CopyTo(window);
        }
    }

    private static void Decode(ReadOnlySpan<byte> bytes, Span<float> samples)
    {
        if (BitConverter.IsLittleEndian)
            MemoryMarshal.Cast<byte, float>(bytes).CopyTo(samples);
        else
            BinaryPrimitives.ReverseEndianness(MemoryMarshal.Cast<byte, int>(bytes), MemoryMarshal.Cast<float, int>(samples));
    }
}
