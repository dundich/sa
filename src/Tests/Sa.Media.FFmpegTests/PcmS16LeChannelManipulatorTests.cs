using Sa.Media.FFmpeg;

namespace Sa.Media.FFmpegTests;

public sealed class PcmS16LeChannelManipulatorTests : IDisposable
{
    private readonly TempDirectory _output = new();

    public void Dispose() => _output.Dispose();

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("./data/input.mp3")]
    [InlineData("./data/stereo_join.wav")]
    public async Task SplitAsync_WithValidInput_CreatesExpectedOutputFiles(string inputPath)
    {
        // Arrange
        var splitter = FFmpegClient.Create().Channels;

        string outputPath = _output.Combine("output.wav_");

        // Act
        var result = await splitter.SplitAsync(
            inputPath, outputPath,
            new SplitOptions { SampleRate = 16000, DecodingErrorPolicy = DecodingErrorPolicy.BestEffort },
            cancellationToken: CancellationToken);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.EndsWith("output_channel_0.wav_", result[0]);
        Assert.EndsWith("output_channel_1.wav_", result[1]);
        Assert.All(result, file => Assert.True(File.Exists(file), file));

        (int? channels, int? sampleRate) = await FFmpegClient.Create().Probe.GetChannelsAndSampleRateAsync(result[0], cancellationToken: CancellationToken);

        Assert.Equal(1, channels);
        Assert.Equal(16000, sampleRate);
    }


    [Fact]
    public async Task JoinAsync_CallsFFmpegWithJoinFilter()
    {
        // Arrange

        var manipulator = FFmpegClient.Create().Channels;

        string outputPath = _output.Combine("stereo_join.wav_");

        // Act
        var result = await manipulator.JoinAsync(
            "./data/side_left.wav"
            , "./data/side_right.wav"
            , outputPath
            , new ChannelOptions { SampleRate = 16000, DecodingErrorPolicy = DecodingErrorPolicy.BestEffort }
            , cancellationToken: CancellationToken);

        // Assert
        Assert.Equal(outputPath, result);
        Assert.True(File.Exists(result));

        (int? channels, int? sampleRate) =
            await FFmpegClient.Create().Probe.GetChannelsAndSampleRateAsync(result, cancellationToken: CancellationToken);

        Assert.Equal(2, channels);
        Assert.Equal(16000, sampleRate);
    }
}
