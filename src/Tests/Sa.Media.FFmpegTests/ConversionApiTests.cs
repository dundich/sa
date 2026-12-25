using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;

namespace Sa.Media.FFmpegTests;

public sealed class ConversionApiTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private const string Input = "./data/12345.wav";
    private readonly IFFmpegExecutor _encoder = FFmpegClient.Create().Encoder;

    [Fact]
    public async Task AllRoutes_ProduceSameRawAudioAndReportDeliveredBytes()
    {
        using var work = new TempDirectory();
        var options = new AudioConversionOptions(AudioOutputFormat.RawS16Le);
        var file = await _encoder.ConvertFileAsync(Input, work.Combine("a.raw"), options, cancellationToken: TestToken);
        var expected = File.ReadAllBytes(file.OutputPath);
        using var source = File.OpenRead(Input);
        var staged = await _encoder.ConvertStreamToFileAsync(source, "wav", work.Combine("b.raw"), options, cancellationToken: TestToken);
        Assert.Equal(expected, File.ReadAllBytes(staged.OutputPath));
        Assert.True(source.CanRead);
        source.Position = 0;
        using var destination = new MemoryStream();
        destination.WriteByte(42);
        var direct = await _encoder.ConvertStreamAsync(source, "wav", destination, options, TestToken);
        Assert.Equal(expected, destination.ToArray()[1..]);
        Assert.True(destination.CanWrite);
        using var pipe = new MemoryStream();
        var fromFile = await _encoder.ConvertFileToStreamAsync(Input, pipe, options, TestToken);
        Assert.Equal(expected, pipe.ToArray());
        var callback = await _encoder.ConvertFileToStreamAsync(Input, (s, ct) => s.CopyToAsync(Stream.Null, ct), options, TestToken);
        foreach (var result in new ConversionResult[] { file, staged, direct, fromFile, callback })
        {
            Assert.Equal(options.Format, result.Format);
            Assert.Equal(expected.LongLength, result.BytesWritten);
            Assert.True(result.Elapsed > TimeSpan.Zero);
            Assert.Empty(result.StandardError);
        }
    }

    [Fact]
    public async Task StreamToFile_ResolvesDirectoryAndValidatesBeforeReading()
    {
        using var work = new TempDirectory();
        var encoder = FFmpegClient.Create(new FFmpegOptions { WritableDirectory = work.Path }).Encoder;
        using var input = File.OpenRead(Input);
        var output = await encoder.ConvertStreamToFileAsync(input, "wav", "out.wav", cancellationToken: TestToken);
        Assert.Equal(work.Combine("out.wav"), output.OutputPath);
        Assert.Equal(new FileInfo(output.OutputPath).Length, output.BytesWritten);
        input.Position = 0;
        await Assert.ThrowsAsync<IOException>(() =>
            encoder.ConvertStreamToFileAsync(input, "wav", "out.wav", overwrite: false, cancellationToken: TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            encoder.ConvertStreamToFileAsync(input, "wav -i extra", "out.wav", cancellationToken: TestToken));
        Assert.Equal(0, input.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamToFile_FailureOrCancellationPreservesDestination(bool cancel)
    {
        using var work = new TempDirectory();
        string output = work.Combine("out.wav");
        File.WriteAllText(output, "old");
        using var input = new MemoryStream([1, 2, 3]);
        if (cancel)
        {
            var token = new CancellationToken(canceled: true);
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                _encoder.ConvertStreamToFileAsync(input, "wav", output, cancellationToken: token));
            Assert.Equal(token, error.CancellationToken);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ProcessExecutionResultException>(() =>
                _encoder.ConvertStreamToFileAsync(input, "wav", output, cancellationToken: TestToken));
            Assert.NotEqual(0, error.ExitCode);
        }
        Assert.True(input.CanRead);
        Assert.Equal("old", File.ReadAllText(output));
        Assert.Single(Directory.GetFiles(work.Path));
    }

    [Fact]
    public async Task StreamOutput_RejectsEarlyReturnAndEmptySuccess()
    {
        await Assert.ThrowsAsync<OutputValidationException>(() =>
            _encoder.ConvertFileToStreamAsync(Input, (_, _) => Task.CompletedTask, cancellationToken: TestToken));
        var process = new RecordingProcessExecutor();
        var encoder = new FFmpegExecutor(new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<OutputValidationException>(() =>
            encoder.ConvertStreamAsync(Stream.Null, "wav", (_, _) => Task.CompletedTask, cancellationToken: TestToken));
        process.StandardOutput = "1234";
        process.StandardError = "recovered";
        var options = new AudioConversionOptions { DecodingErrorPolicy = DecodingErrorPolicy.BestEffort };
        var result = await encoder.ConvertFileToStreamAsync(Input, Stream.Null, options, TestToken);
        Assert.Equal("recovered", result.StandardError);
        Assert.Equal(4, result.BytesWritten);
    }

    [Fact]
    public async Task StreamOutput_RejectsAliasingAndPropagatesWriteFailure()
    {
        using var input = File.OpenRead(Input);
        using var same = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => _encoder.ConvertStreamAsync(same, "wav", same, cancellationToken: TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() => _encoder.ConvertFileToStreamAsync(Input, input, cancellationToken: TestToken));
        using var output = new BrokenSink();
        var failure = await Assert.ThrowsAsync<IOException>(() => _encoder.ConvertStreamAsync(input, "wav", output, cancellationToken: TestToken));
        Assert.Same(output.Error, failure);
        Assert.True(input.CanRead);
        Assert.True(output.CanWrite);
    }

    [Fact]
    public async Task NonSeekablePipe_CanFeedAnotherConversionWithoutBuffering()
    {
        using var work = new TempDirectory();
        var output = work.Combine("pipe.wav");
        var first = await _encoder.ConvertFileToStreamAsync(Input, async (pipe, ct) =>
        {
            Assert.False(pipe.CanSeek);
            var second = await _encoder.ConvertStreamToFileAsync(pipe, "ogg", output, cancellationToken: ct);
            Assert.Equal(new FileInfo(output).Length, second.BytesWritten);
        }, new AudioConversionOptions(AudioOutputFormat.OggOpus), TestToken);
        Assert.True(first.BytesWritten > 0);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task CancellationFromDestination_PreservesCallerToken()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _encoder.ConvertFileToStreamAsync(Input, async (_, ct) =>
            {
                await caller.CancelAsync();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }, cancellationToken: caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    private sealed class BrokenSink : MemoryStream
    {
        internal IOException Error { get; } = new("write failed");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(Error);
    }
}
