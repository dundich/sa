using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;

namespace Sa.Media.FFmpegTests;

public sealed class PublicationLockTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PairWaitingForSecondPath_BlocksOnlyOverlappingWriters_AndCancelsCleanly()
    {
        using var work = new TempDirectory();
        var left = work.Combine("out_channel_0.wav");
        var right = work.Combine("out_channel_1.wav");
        var encoder = new FFmpegExecutor(new FFRawExecutor(new RecordingProcessExecutor(), "/ffmpeg", TimeSpan.Zero));
        var probe = new RecordingProcessExecutor { StandardOutput = RecordingProcessExecutor.AudioJson(2, 44100) };
        var channels = new PcmS16LeChannelManipulator(encoder,
            () => new FFprobeExecutor(new FFRawExecutor(probe, "/ffprobe", TimeSpan.Zero)));
        const string Input = "./data/12345.wav";
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var blocked = await PublicationLock.AcquireAsync(right, TestToken);
        var pair = channels.SplitAsync(Input, work.Combine("out.wav"), cancellationToken: caller.Token);
        Assert.False(pair.IsCompleted);
        Assert.False(File.Exists(left));
        var overlapping = encoder.ConvertFileAsync(Input, work.Combine("./out_channel_0.wav"), cancellationToken: TestToken);
        Assert.False(overlapping.IsCompleted);
        var independent = await encoder.ConvertFileAsync(Input, work.Combine("other.wav"), cancellationToken: TestToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        Assert.True(File.Exists(independent.OutputPath));
        await caller.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pair);
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Equal(left, (await overlapping.WaitAsync(TimeSpan.FromSeconds(5), TestToken)).OutputPath);
        Assert.False(File.Exists(right));
        Assert.Empty(Directory.GetFiles(work.Path, ".sa-ffmpeg-*"));
    }

    [Fact]
    public async Task CancelledSingleWriter_DoesNotReleaseAnotherWritersLease()
    {
        using var work = new TempDirectory();
        var path = work.Combine("out.wav");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var encoder = new FFmpegExecutor(new FFRawExecutor(new RecordingProcessExecutor(), "/ffmpeg", TimeSpan.Zero));
        Task<FileConversionResult> next;
        using (await PublicationLock.AcquireAsync(path, TestToken))
        {
            var first = encoder.ConvertFileAsync("./data/12345.wav", path, cancellationToken: caller.Token);
            Assert.False(first.IsCompleted);
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.Empty(Directory.GetFiles(work.Path));
            next = encoder.ConvertFileAsync("./data/12345.wav", path, cancellationToken: TestToken);
            Assert.False(next.IsCompleted);
        }
        Assert.Equal(path, (await next.WaitAsync(TimeSpan.FromSeconds(5), TestToken)).OutputPath);
    }
}
