using Microsoft.Extensions.DependencyInjection;
using Sa.Media;
using Sa.Media.FFmpeg;
using Sa.Media.Onnx;
using Sa.Media.Onnx.Core;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;
using SpeakerSplitOnnx;
using System.Diagnostics;
using System.Globalization;
using SplitOptions = SpeakerSplitOnnx.SplitOptions;

namespace SpeakerSplit.Tests;

public sealed class CallTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static string Call => Path.Combine(AppContext.BaseDirectory, "data", "call.mp3");

    [Fact]
    public async Task Mp3_DecodesActualSamplesAndDeletesTemporaryWave()
    {
        string path;
        using (var input = await InputAudio.OpenAsync(Call, TestToken))
        {
            path = input.WavePath;
            await CheckWaveAsync(path);
        }
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(Call));
        Assert.InRange(new FileInfo(Call).Length, 1L, 1_000_000L);
    }

    [Fact]
    public async Task Wave_PassesThroughWithoutTakingOwnership()
    {
        using var decoded = await InputAudio.OpenAsync(Call, TestToken);
        using (var input = await InputAudio.OpenAsync(decoded.WavePath, TestToken))
            Assert.Equal(decoded.WavePath, input.WavePath);
        Assert.True(File.Exists(decoded.WavePath));
    }

    [Fact]
    public async Task AcousticSplit_FromMp3_RoutesSoloTurnsAndKeepsBothVoicesDuringOverlap()
    {
        using var input = await InputAudio.OpenAsync(Call, TestToken);
        string low = Path.ChangeExtension(input.WavePath, "low.wav");
        string high = Path.ChangeExtension(input.WavePath, "high.wav");
        using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
        var separator = provider.GetRequiredService<ISpeakerSeparator>();
        await separator.SeparateAsync(input.WavePath, low, high, TestToken);
        long offset = await CheckWaveAsync(low);
        Assert.Equal(offset, await CheckWaveAsync(high));
        foreach (var (start, end) in new[] { (19, 22), (83, 87), (224, 228), (283, 286) })
            Assert.True(Energy(low, offset, start, end) > 20 * Energy(high, offset, start, end));
        foreach (var (start, end) in new[] { (27, 31), (52, 54), (182, 185), (272, 276) })
            Assert.True(Energy(high, offset, start, end) > 20 * Energy(low, offset, start, end));
        Assert.True(Energy(low, offset, 261, 263) > 0);
        Assert.True(Energy(high, offset, 261, 263) > 0);
    }

    [Fact(Explicit = true)]
    [Trait("kind", "live")]
    public async Task SeparateCall_WithLocalModels_ProducesTwoAlignedTracks()
    {
        string models = await PrepareModelsAsync(TestToken);
        using var input = await InputAudio.OpenAsync(Call, TestToken);
        string? cache = Environment.GetEnvironmentVariable("SA_SPEAKER_CACHE");
        using var provider = new ServiceCollection()
            .AddSaOnnxSpeakers(o =>
            {
                o.ModelsDirectory = models;
                o.CacheDirectory = cache;
            })
            .BuildServiceProvider();
        var separator = provider.GetRequiredService<ISpeakerSeparator>();
        string a = Path.ChangeExtension(input.WavePath, "a.wav");
        string b = Path.ChangeExtension(input.WavePath, "b.wav");
        await separator.SeparateAsync(input.WavePath, a, b, TestToken);
        long offset = await CheckWaveAsync(a);
        Assert.Equal(offset, await CheckWaveAsync(b));
        // Independent solo passages and one overlap. Either track may be first.
        if (Energy(a, offset, 19, 22) < Energy(b, offset, 19, 22)) (a, b) = (b, a);
        Assert.True(Energy(a, offset, 19, 22) > 100 * Energy(b, offset, 19, 22));
        Assert.True(Energy(b, offset, 27, 31) > 100 * Energy(a, offset, 27, 31));
        Assert.True(Energy(a, offset, 261, 263) > 0);
        Assert.True(Energy(b, offset, 261, 263) > 0);
    }

    private static async Task<string> PrepareModelsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string directory = SplitOptions.DefaultModels();
        string? custom = Environment.GetEnvironmentVariable("SA_SPEAKER_MODELS");
        string models = string.IsNullOrWhiteSpace(custom) ? directory : Path.GetFullPath(custom);
        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            ArgumentList = { "./download-models.sh", models }
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Bash.");
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }

        Assert.True(process.ExitCode == 0, $"download-models.sh failed with exit code {process.ExitCode}.");
        return models;
    }

    private static double Energy(string path, long offset, int from, int to)
    {
        using BinaryReader reader = new(File.OpenRead(path));
        reader.BaseStream.Position = offset + from * 8000L * sizeof(double);
        double energy = 0;
        for (int i = from * 8000; i < to * 8000; ++i)
        {
            double sample = reader.ReadDouble();
            Assert.InRange(sample, -1.0, 1.0);
            energy += sample * sample;
        }
        return energy;
    }

    private static async Task<long> CheckWaveAsync(string path)
    {
        await using var reader = AsyncWavReader.CreateFromFile(path);
        var header = await reader.GetHeaderAsync(TestToken);
        Assert.Equal(8000u, header.SampleRate);
        Assert.Equal(1, header.NumChannels);
        Assert.True(header.IsIeeeFloat);
        Assert.Equal(64, header.BitsPerSample);
        Assert.Equal(2_468_800u * sizeof(double), header.DataSize);
        return header.DataOffset;
    }

    [Theory]
    [InlineData(8000, "pcm_s16le")]
    [InlineData(16000, "pcm_s24le")]
    [InlineData(44100, "pcm_f32le")]
    [InlineData(48000, "pcm_f64le")]
    public async Task ConvertedCall_PreservesNativeSamplesAcrossBlocks(int rate, string codec)
    {
        var temp = Directory.CreateTempSubdirectory("SpeakerSplit-test-");
        try
        {
            string source = Path.Combine(temp.FullName, "source.wav");
            string a = Path.Combine(temp.FullName, "first.wav");
            string b = Path.Combine(temp.FullName, "second.wav");
            await FFmpegClient.Create().Encoder.Raw.ExecuteAsync(
                ["-nostdin", "-v", "error", "-i", Call, "-ss", "19", "-t", "8", "-ac", "1",
                    "-ar", rate.ToString(CultureInfo.InvariantCulture), "-c:a", codec, source],
                throwOnError: true, cancellationToken: TestToken);

            // Fix the turns so this checks the actual decoder and resampler without downloading models.
            var model = new TwoTurns();
            await new TwoSpeakerSeparator(model, model, model).SeparateAsync(source, a, b, TestToken);
            await using var reader = AsyncWavReader.CreateFromFile(source);
            var header = await reader.GetHeaderAsync(TestToken);
            Assert.Equal((uint)rate, header.SampleRate);
            using var first = new BinaryReader(File.OpenRead(a));
            using var second = new BinaryReader(File.OpenRead(b));
            int length = (int)header.DataSize / header.BlockAlign;
            await CheckOutputAsync(first.BaseStream, rate, length);
            await CheckOutputAsync(second.BaseStream, rate, length);
            int position = 0;
            await foreach (var chunk in reader.ReadChannelChunksAsync(0, 4096, AudioEncoding.IeeeFloat64Bit, TestToken))
            {
                for (int i = 0; i < chunk.Samples.Length; i += sizeof(double))
                {
                    double sum = first.ReadDouble() + second.ReadDouble();
                    if (position % 101 == 0 && position > rate / 100 && position < length - rate / 100)
                        Assert.Equal(BitConverter.ToDouble(chunk.Samples.Span[i..]), sum, 12);
                    ++position;
                }
            }
            Assert.Equal(length, position);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static async Task CheckOutputAsync(Stream stream, int rate, int length)
    {
        await using var reader = AsyncWavReader.Create(stream);
        var header = await reader.GetHeaderAsync(TestToken);
        Assert.Equal((uint)rate, header.SampleRate);
        Assert.Equal(length * sizeof(double), (int)header.DataSize);
        Assert.True(header.IsIeeeFloat);
        Assert.Equal(64, header.BitsPerSample);
        stream.Position = header.DataOffset;
    }

    private sealed class TwoTurns : ISpeakerModel
    {
        private int _calls;

        float[] ISpeakerModel.InferWindow(Memory<float> input, CancellationToken cancellationToken)
        {
            if (++_calls > 1) return _calls % 2 == 0 ? [1, 0] : [0, 1];
            Assert.Equal(160000, input.Length);
            Assert.True(input.Span.ContainsAnyExceptInRange(-0.01f, 0.01f));
            float[] scores = new float[589 * 7];
            for (int i = 0; i < 589; ++i)
                scores[i * 7 + (i < 235 ? 1 : 2)] = 1;
            return scores;
        }
    }
}
