using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;
using Sa.Media.Speakers.Shared;
using System.Runtime.InteropServices;

namespace Sa.MediaTests.Speakers.Fft;

public sealed class AcousticSeparatorTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static double Voice(int i, int rate, int pitch)
    {
        double value = 0;
        for (int h = 1; h <= 7; h++)
            value += 0.11 * Math.Sin(2 * Math.PI * pitch * ((double)i / rate) * h) / Math.Sqrt(h);
        return value;
    }

    private static MemoryStream MakeWave(double[] samples, int rate)
    {
        var stream = new MemoryStream();
        Wave.WriteHeader(stream, samples.Length, rate);
        stream.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        stream.Position = 0;
        return stream;
    }

    private static async Task<double[]> ReadAsync(MemoryStream output, int rate)
    {
        output.Position = 0;
        await using var reader = AsyncWavReader.Create(output);
        var header = await reader.GetHeaderAsync(TestToken);
        Assert.True(header.IsIeeeFloat);
        Assert.Equal(64, header.BitsPerSample);
        Assert.Equal((uint)rate, header.SampleRate);
        return MemoryMarshal.Cast<byte, double>(output.GetBuffer().AsSpan((int)header.DataOffset, (int)header.DataSize)).ToArray();
    }

    [Theory]
    [InlineData(8000, 126, 217)]
    [InlineData(16000, 141, 196)]
    [InlineData(44100, 185, 283)]
    public async Task Split_PreservesSoloAndSeparatesSimultaneousHarmonics(int rate, int low, int high)
    {
        var samples = new double[6 * rate + 13];
        for (int i = 0; i < samples.Length; ++i)
            samples[i] = (i < 4 * rate ? Voice(i, rate, low) : 0) + (i >= 2 * rate ? Voice(i, rate, high) : 0);

        using var source = MakeWave(samples, rate);
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
        var separator = provider.GetRequiredService<ISpeakerSeparator>();
        await separator.SeparateAsync(source, first, second, TestToken);
        var a = await ReadAsync(first, rate);
        var b = await ReadAsync(second, rate);
        Assert.Equal(samples.Length, a.Length);
        Assert.Equal(samples.Length, b.Length);
        Assert.True(source.CanRead);
        Assert.Equal(samples[rate + 7], a[rate + 7]);
        Assert.Equal(samples[5 * rate + 7], b[5 * rate + 7]);
        double aa = 0, ab = 0, ba = 0, bb = 0;
        for (int i = 3 * rate; i < 4 * rate - rate / 4; i++)
        {
            double x = Voice(i, rate, low), y = Voice(i, rate, high);
            aa += a[i] * x;
            ab += a[i] * y;
            ba += b[i] * x;
            bb += b[i] * y;
            if (i % 71 == 0) Assert.Equal(samples[i], a[i] + b[i], 11);
        }
        Assert.True(aa > 2 * Math.Abs(ab), $"First track projections {aa} vs {ab}");
        Assert.True(bb > 2 * Math.Abs(ba), $"Second track projections {bb} vs {ba}");
    }

    // An octave alone must not trigger the mask, even when overlap separation is on.
    [Theory]
    [InlineData(126, 217, false)]
    [InlineData(120, 240, true)]
    public async Task KeyedSeparator_DisabledOrAmbiguousOverlap_StaysOnOneTrack(int low, int high, bool overlaps)
    {
        const int rate = 8000;
        var samples = new double[6 * rate];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (i < 4 * rate ? Voice(i, rate, low) : 0) + (i >= 2 * rate ? Voice(i, rate, high) : 0);

        using var provider = new ServiceCollection().AddKeyedSaFft("solo", o =>
        {
            o.MinPitchHz = 98;
            o.MaxPitchHz = 246;
            o.TimbreWeight = 0;
            o.SeparateOverlaps = overlaps;
        }).BuildServiceProvider();
        var separator = provider.GetRequiredKeyedService<ISpeakerSeparator>("solo");
        provider.GetRequiredKeyedService<IOptions<FftOptions>>("solo").Value.SeparateOverlaps = !overlaps;
        using var source = MakeWave(samples, rate);
        using var first = new MemoryStream();
        using var second = new MemoryStream();
        await separator.SeparateAsync(source, first, second, TestToken);
        var a = await ReadAsync(first, rate);
        var b = await ReadAsync(second, rate);
        Assert.Equal(samples[rate + 7], a[rate + 7]);
        Assert.Equal(samples[5 * rate + 7], b[5 * rate + 7]);
        int index = 3 * rate + 7;
        Assert.True(a[index] == 0 || b[index] == 0);
        Assert.Equal(samples[index], a[index] + b[index]);
    }

    [Fact]
    public async Task InvalidRecording_DeletesPartialFilesAndProtectsExistingOutputs()
    {
        using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
        var separator = provider.GetRequiredService<ISpeakerSeparator>();
        using TempDirectory folder = new();
        string input = folder.Combine("input.wav"), a = folder.Combine("a.wav"), b = folder.Combine("b.wav");
        using var wave = MakeWave(new double[8000], 8000);
        await File.WriteAllBytesAsync(input, wave.ToArray(), TestToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => separator.SeparateAsync(input, a, b, TestToken));
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        await Assert.ThrowsAsync<IOException>(() => separator.SeparateAsync(input, a, input, TestToken));
        Assert.False(File.Exists(a));
        Assert.Equal(wave.ToArray(), await File.ReadAllBytesAsync(input, TestToken));
    }

    [Fact]
    public async Task Canceled_LeavesCallerStreamsOpenAndUnwritten()
    {
        using var source = new MemoryStream();
        using var a = new MemoryStream();
        using var b = new MemoryStream();
        using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
        var separator = provider.GetRequiredService<ISpeakerSeparator>();
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => separator.SeparateAsync(source, a, b, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.True(source.CanRead && a.CanWrite && b.CanWrite);
        Assert.Equal(0, a.Length + b.Length);
    }
}
