using Sa.Media;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Onix.Core;
using Sa.Media.Speakers.Shared;
using System.Runtime.InteropServices;

namespace Sa.MediaTests.Speakers;

public sealed class TwoSpeakerSeparatorTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Model(Func<ReadOnlySpan<float>, float[]> run) : ISpeakerModel
    {
        float[] ISpeakerModel.InferWindow(Memory<float> input, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return run(input.Span);
        }
    }

    [Fact]
    public void ModelInput_InterpolatesThroughPaddingAndClearsPreviousWindow()
    {
        var echo = new Model(samples => samples.ToArray());
        using var tensor = new ModelInput();
        double[] full = [1, 1, 1, 1];
        Assert.Equal(new float[] { 1, 1, 1, 1, 1, 1, 1, 1 }, tensor.Analyze(echo, full, TestToken));
        double[] tail = [1, -0.5];
        Assert.Equal(new float[] { 1, .25f, -.5f, -.25f, 0, 0, 0, 0 }, tensor.Analyze(echo, tail, 4, TestToken));
        Assert.Equal(new float[] { 1, .25f, -.5f, -.5f }, tensor.Analyze(echo, tail, TestToken));
    }

    // Different signs encode the two speakers for the fake embedding. Alternate pulses
    // are orthogonal, so the separator can return the exact sources in arbitrary order.
    private static double[] Call(bool overlap)
    {
        double[] input = new double[6 * Wave.Rate + 7];
        for (int i = 0; i < input.Length; ++i)
        {
            if (i % 4 == 0 && i < (overlap ? 4 : 2) * Wave.Rate) input[i] = 0.4;
            if (i % 4 == 2 && i >= 2 * Wave.Rate) input[i] = -0.3;
        }
        return input;
    }

    private static TwoSpeakerSeparator Create(bool overlap, bool reverse)
    {
        return new TwoSpeakerSeparator(new Model(input =>
        {
            Assert.Equal(160000, input.Length);
            var output = new float[589 * 7];
            for (int row = 0; row < 589; row++)
            {
                int center = 495 + row * 270;
                int label = center < 32000 ? 1 : overlap && center < 64000 ? 4 : 2;
                output[row * 7 + label] = 1;
            }
            return output;
        }), new Model(input =>
        {
            double sum = 0;
            foreach (float sample in input) sum += sample;
            return sum > 0 ? [1, 0] : [0, 1];
        }), new Model(input =>
        {
            Assert.True(overlap);
            var output = new float[2 * input.Length];
            for (int i = 0; i < input.Length; ++i)
            {
                output[2 * i + (reverse ? 1 : 0)] = -2 * Math.Max(input[i], 0);
                output[2 * i + (reverse ? 0 : 1)] = 3 * Math.Min(input[i], 0);
            }
            return output;
        }));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Separate_PreservesSoloAndResolvesOverlap(bool overlap, bool reverse)
    {
        var input = Call(overlap);
        var (a, b) = Create(overlap, reverse).Separate(input, TestToken);
        Assert.Equal(input.Length, a.Length);
        Assert.Equal(input.Length, b.Length);
        if (a[8000] == 0) (a, b) = (b, a);
        Assert.Equal(0.4, a[8000]);
        Assert.Equal(0, b[8000]);
        Assert.Equal(-0.3, b[40002]);
        Assert.Equal(0, a[40002]);
        Assert.Equal(overlap ? 0.4 : 0, a[24000], 5);
        Assert.Equal(-0.3, b[24002], 5);
        Assert.Equal(0, b[24000], 5);
        Assert.Equal(0, a[24002], 5);
    }

    [Fact]
    public async Task SeparateAsync_WritesFloat64AndProtectsExistingFiles()
    {
        using TempDirectory folder = new();
        string source = folder.Combine("input.wav"), a = folder.Combine("a.wav"), b = folder.Combine("b.wav");
        var samples = Call(false);
        using (var stream = File.Create(source))
        {
            Wave.WriteHeader(stream, samples.Length, Wave.Rate);
            stream.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        }
        var original = await File.ReadAllBytesAsync(source, TestToken);

        var separator = Create(false, false);
        await Assert.ThrowsAsync<IOException>(() => separator.SeparateAsync(source, a, source, TestToken));
        Assert.False(File.Exists(a));
        Assert.Equal(original, await File.ReadAllBytesAsync(source, TestToken));
        await separator.SeparateAsync(source, a, b, TestToken);
        foreach (var path in new[] { a, b })
        {
            await using var reader = AsyncWavReader.CreateFromFile(path);
            var header = await reader.GetHeaderAsync(TestToken);
            Assert.Equal(WaveFormatType.IeeeFloat, header.AudioFormat);
            Assert.Equal(64, header.BitsPerSample);
            Assert.Equal(1, header.NumChannels);
            Assert.Equal(8000u, header.SampleRate);
            Assert.Equal((uint)samples.Length * sizeof(double), header.DataSize);
        }
    }

    [Fact]
    public void Separate_RejectsInvalidAndInsufficientInput()
    {
        var separator = Create(false, false);
        Assert.Throws<ArgumentException>(() => separator.Separate([double.NaN], TestToken));
        Assert.Throws<InvalidDataException>(() => separator.Separate(new double[Wave.Rate], TestToken));
    }

    [Fact]
    public void Separate_HonorsCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() => Create(false, false).Separate([0], cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public void RestoreLevels_RecoversMixtureEvenWhenNeitherEstimateIsExact()
    {
        double[] input = [0.4, 0.1, 0.3, -0.5];
        double[] a = [-2, 0, -1.5, 0], b = [0, 0.1, 0, -1];
        OverlapSeparator.RestoreLevels(input, a, b);
        for (int i = 0; i < input.Length; ++i)
            Assert.Equal(input[i], a[i] + b[i], 12);
        Assert.True(a[0] > 0.35);
        Assert.True(b[3] < -0.4);
    }

    [Theory]
    [InlineData(125, 250, 2)]
    [InlineData(215, 250, 1)]
    public void PitchGuide_ChangesAmbiguousTurnOnlyForDistinctPitchRanges(int low, int high, int expected)
    {
        var samples = new double[Wave.Rate / 2];
        for (int i = 0; i < samples.Length; ++i)
            samples[i] = Math.Sin(2 * Math.PI * high * i / Wave.Rate);
        int[] activity = [.. Enumerable.Repeat(1, 50)];
        new PitchGuide(low, high).Refine(samples, activity);
        Assert.All(activity, value => Assert.Equal(expected, value));
    }

    [Fact]
    public void Render_LongOverlapIncludesTailAndKeepsBothSignals()
    {
        double[] samples = [.. Enumerable.Repeat(0.5, 6 * Wave.Rate + 7)];
        int[] masks = [.. Enumerable.Repeat(3, 601)];
        int calls = 0;
        using var input = new SampleSource(samples);
        using var writer = new TrackWriter(input);
        using var analysis = new AnalysisSource(input);
        Tracks.Render(analysis, masks, (block, ct) =>
        {
            Assert.Equal(TestToken, ct);
            calls++;
            return (block.ToArray(), block.ToArray());
        }, writer, TestToken);
        var (a, b) = writer.Buffers;
        Assert.Equal(2, calls);
        Assert.Equal(0.5, a[5 * Wave.Rate]);
        Assert.Equal(0.5, b[5 * Wave.Rate]);
        Assert.True(a[^1] > 0);
        Assert.True(b[^1] > 0);
    }

    [Fact]
    public void PitchGuide_CatchesAChangeWithinAShortTurn()
    {
        var samples = new double[Wave.Rate * 4 / 5];
        for (int i = 0; i < samples.Length; ++i)
        {
            int pitch = i < samples.Length / 2 ? 140 : 255;
            samples[i] = Math.Sin(2 * Math.PI * pitch * i / Wave.Rate);
        }
        int[] activity = [.. Enumerable.Repeat(1, 80)];
        new PitchGuide(135, 210).Refine(samples, activity);
        Assert.Equal(1, activity[10]);
        Assert.Equal(2, activity[70]);
    }

    private sealed class ForwardStream : MemoryStream
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Rewind() => base.Position = 0;
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(44100)]
    [InlineData(48000)]
    public async Task Stream_PreservesRateAndMatchesArrayWithoutSeekingOutputs(int rate)
    {
        var samples = new double[6 * rate + 7];
        var random = new Random(7);
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (i < 3 * rate ? 0.4 : -0.3) * random.NextDouble();
        var separator = Create(true, true);
        var (x, y) = separator.Separate(samples, rate, TestToken);
        using var source = new ForwardStream();
        Wave.WriteHeader(source, samples.Length, rate);
        source.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
        source.Rewind();
        using var a = new ForwardStream();
        using var b = new ForwardStream();
        await separator.SeparateAsync(source, a, b, TestToken);
        Assert.True(source.CanRead);
        Assert.True(a.CanWrite && b.CanWrite);
        await VerifyTrackAsync(a, x, rate);
        await VerifyTrackAsync(b, y, rate);
        Assert.Equal(samples[rate], x[rate] + y[rate]);
        Assert.Equal(samples[3 * rate], x[3 * rate] + y[3 * rate], 12);
        Assert.Equal(samples[5 * rate], x[5 * rate] + y[5 * rate]);
    }

    private static async Task VerifyTrackAsync(ForwardStream track, double[] expected, int rate)
    {
        track.Rewind();
        await using var reader = AsyncWavReader.Create(track);
        var header = await reader.GetHeaderAsync(TestToken);
        Assert.Equal((uint)rate, header.SampleRate);
        Assert.Equal(expected.Length * sizeof(double), (int)header.DataSize);
        Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(
            track.GetBuffer().AsSpan((int)header.DataOffset, (int)track.Length - (int)header.DataOffset)));
    }

    [Fact]
    public async Task Stream_RejectsAliasedStreamsAndHonorsCancellation()
    {
        var separator = Create(false, false);
        using var input = new MemoryStream();
        using var a = new MemoryStream();
        using var b = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => separator.SeparateAsync(input, a, a, TestToken));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => separator.SeparateAsync(input, a, b, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(0, a.Length);
        Assert.Equal(0, b.Length);
    }

    [Fact]
    public async Task Stream_MultipleWindowsAndPartialTail_PreservePcm16()
    {
        const int length = 28 * Wave.Rate + 7;
        using var input = new MemoryStream();
        input.WriteByte(42);
        using (var writer = new BinaryWriter(input, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + 2 * length);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((ushort)1);
            writer.Write((ushort)1);
            writer.Write(Wave.Rate);
            writer.Write(Wave.Rate * 2);
            writer.Write((ushort)2);
            writer.Write((ushort)16);
            writer.Write("data"u8);
            writer.Write(uint.MaxValue); // Unknown data size, nonzero starting position.
            for (int i = 0; i < length; ++i)
                writer.Write((short)(i % 3 == 0 ? 0 : i < Wave.Rate * 2 ? 4096 : -4096));
        }
        input.Position = 1;
        using var a = new MemoryStream();
        using var b = new MemoryStream();
        await Create(false, false).SeparateAsync(input, a, b, TestToken);
        Assert.Equal(58 + length * sizeof(double), a.Length);
        Assert.Equal(a.Length, b.Length);
        for (int i = 100; i < length - 100; i += 701)
        {
            double sample = BitConverter.ToDouble(a.GetBuffer(), 58 + i * 8) + BitConverter.ToDouble(b.GetBuffer(), 58 + i * 8);
            Assert.Equal(i % 3 == 0 ? 0 : i < Wave.Rate * 2 ? 0.125 : -0.125, sample, 12);
        }
    }
}
