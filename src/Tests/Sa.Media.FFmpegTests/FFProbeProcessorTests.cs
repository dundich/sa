using Sa.Media.FFmpeg;

namespace Sa.Media.FFmpegTests;

public sealed class FFProbeProcessorTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    static IFFprobeExecutor Processor => FFmpegClient.Create().Probe;

    [Theory]
    [InlineData("./data/ffout.wav")]
    [InlineData("./data/input.mp3")]
    [InlineData("./data/input.wav")]
    [InlineData("./data/input.ogg")]
    public async Task GetAudioChannelCount_ShouldBeWork(string testFilePath)
    {
        // Act
        var (channels, sampleRate) = await Processor.GetAudioInfoAsync(testFilePath, cancellationToken: CancellationToken);
        Assert.InRange(TestValue.Required(channels), 1, 2);
        Assert.True(sampleRate >= 8000);
    }

    [Theory]
    [InlineData("./data/ffout.wav")]
    [InlineData("./data/input.mp3")]
    [InlineData("./data/input.wav")]
    [InlineData("./data/input.ogg")]
    public async Task GetMetaInfo_CorrectlyReadsRealFile(string testFilePath)
    {
        // Act
        var result = await Processor.GetAudioInfoAsync(testFilePath, cancellationToken: CancellationToken);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.Duration > TimeSpan.Zero);
        Assert.False(string.IsNullOrWhiteSpace(result.FormatName));
        Assert.True(result.BitRate > 0);
    }


    [Theory]
    [InlineData("./data/ffout.wav")]
    [InlineData("./data/input.mp3")]
    [InlineData("./data/input.wav")]
    [InlineData("./data/input.ogg")]
    public async Task GetMetaInfo_CorrectlyReadsAsStream(string testFilePath)
    {
        var ext = Path.GetExtension(testFilePath).TrimStart('.');
        using var stream = File.OpenRead(testFilePath);
        // Act
        var result = await Processor.GetAudioInfoAsync(stream, ext, cancellationToken: CancellationToken);

        Assert.Equal(ext, result.FormatName);
    }
}
