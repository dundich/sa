using Sa.Media;
using Sa.Media.Speakers.Shared;

namespace Sa.MediaTests.Speakers;

public sealed class SampleSourceTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(AudioEncoding.Pcm8BitUnsigned)]
    [InlineData(AudioEncoding.Pcm16BitSigned)]
    [InlineData(AudioEncoding.Pcm24BitSigned)]
    [InlineData(AudioEncoding.Pcm32BitSigned)]
    [InlineData(AudioEncoding.IeeeFloat32Bit)]
    [InlineData(AudioEncoding.IeeeFloat64Bit)]
    public async Task DecodeInPlace_PreservesPrecisionOverlapAndBackwardReads(AudioEncoding format)
    {
        const int length = SampleSource.Capacity + 19;
        int stride = format.GetBytesPerSample();
        int bytes = length * stride;
        using var input = new MemoryStream();
        input.WriteByte(42);
        using var writer = new BinaryWriter(input, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)format.GetWaveFormatType());
        writer.Write((ushort)1);
        writer.Write(Wave.Rate);
        writer.Write(Wave.Rate * stride);
        writer.Write((ushort)stride);
        writer.Write((ushort)(stride * 8));
        writer.Write("data"u8);
        writer.Write(bytes);
        var data = new byte[bytes];
        var random = new Random(733);
        random.NextBytes(data);
        if (format is AudioEncoding.IeeeFloat32Bit or AudioEncoding.IeeeFloat64Bit)
        {
            var encode = SampleConverter.GetConverter(format);
            for (int i = 0; i < length; i++)
                encode(random.NextDouble() * 2 - 1, data.AsMemory(i * stride, stride));
        }
        writer.Write(data);
        input.Position = 1;

        var convert = SampleConverter.GetNormalizedConverter(format);
        using var source = await SampleSource.OpenAsync(input, TestToken);
        Check(0, SampleSource.Capacity);
        Check(SampleSource.Capacity - 17, 36);
        Check(7, SampleSource.Capacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => source.Read(length - 1, 2));

        void Check(int start, int count)
        {
            var samples = source.Read(start, count);
            for (int i = 0; i < count; ++i)
                Assert.Equal(convert(data.AsSpan((start + i) * stride, stride)), samples[i]);
        }
    }
}
