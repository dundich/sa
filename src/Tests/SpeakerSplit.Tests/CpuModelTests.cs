using Sa.Media.Speakers.Onnx;
using Sa.Media.Speakers.Onnx.Core;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SpeakerSplit.Tests;

public sealed class CpuModelTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public void Cache_ReadsOnlyRequestedSliceAndRejectsTruncation()
    {
        var temp = Directory.CreateTempSubdirectory("SpeakerSplit-cache-");
        try
        {
            byte[] weights = [1, 2, 3];
            File.WriteAllBytes(Path.Combine(temp.FullName, "embedding.onnx"), weights);
            var cache = temp.CreateSubdirectory(Convert.ToHexString(SHA256.HashData(weights)));
            float[] samples = [1, 2, 3, 4];
            var input = samples.AsMemory(1, 2);
            string hash = Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(input.Span)));
            string path = Path.Combine(cache.FullName, hash + ".bin");
            float[] output = [0.25f, -0.75f];
            File.WriteAllBytes(path, MemoryMarshal.AsBytes(output.AsSpan()));
            using var model = new CpuModel(temp.FullName, "embedding", temp.FullName);
            Assert.Equal(output, ((ISpeakerModel)model).InferWindow(input, TestToken));
            File.WriteAllBytes(path, [1]);
            Assert.Throws<InvalidDataException>(() => ((ISpeakerModel)model).InferWindow(input, TestToken));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
