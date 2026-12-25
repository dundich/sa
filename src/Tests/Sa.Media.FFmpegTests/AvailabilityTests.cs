using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;

namespace Sa.Media.FFmpegTests;

public sealed class AvailabilityTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BothBundledToolsReportTheirOwnVersion()
    {
        var client = FFmpegClient.Create();
        var report = await client.CheckAvailabilityAsync(cancellationToken: TestToken);
        Assert.True(report.IsAvailable);
        Assert.Null(report.FFmpeg.Error);
        Assert.Null(report.FFprobe.Error);
        Assert.Equal(client.Encoder.Raw.ExecutablePath, report.FFmpeg.ExecutablePath);
        Assert.Equal(client.Probe.Raw.ExecutablePath, report.FFprobe.ExecutablePath);
        Assert.False(string.IsNullOrEmpty(report.FFmpeg.Version));
        Assert.False(string.IsNullOrEmpty(report.FFprobe.Version));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WrongToolWithSuccessfulExitDoesNotHideHealthySibling(bool wrongProbe)
    {
        var binaries = FFmpegClient.Create();
        string path = wrongProbe ? binaries.Encoder.Raw.ExecutablePath : binaries.Probe.Raw.ExecutablePath;
        var client = FFmpegClient.Create(new FFmpegOptions { ExecutablePath = path, ProbeExecutablePath = path });
        var report = await client.CheckAvailabilityAsync(cancellationToken: TestToken);
        Assert.False(report.IsAvailable);
        Assert.True((wrongProbe ? report.FFmpeg : report.FFprobe).IsAvailable);
        var wrong = wrongProbe ? report.FFprobe : report.FFmpeg;
        Assert.False(wrong.IsAvailable);
        Assert.IsType<OutputValidationException>(wrong.Error);
    }

    [Fact]
    public async Task QueueWaitIsBoundedAndChecksAreNotCached()
    {
        var client = FFmpegClient.Create(new FFmpegOptions
        {
            MaxConcurrentConversions = 1,
            QueueTimeout = Timeout.InfiniteTimeSpan
        });
        await client.Encoder.Raw.ExecuteStdOutAsync(["-version"], Stream.Null, async (output, ct) =>
        {
            await output.CopyToAsync(Stream.Null, ct);
            var report = await client.CheckAvailabilityAsync(TimeSpan.FromMilliseconds(250), ct);
            Assert.IsType<ProcessTimeoutException>(report.FFmpeg.Error);
        }, timeout: TimeSpan.FromSeconds(10), cancellationToken: TestToken);
        Assert.True((await client.CheckAvailabilityAsync(cancellationToken: TestToken)).IsAvailable);
    }

    [Fact]
    public async Task CancellationWhileWaiting_PreservesCallerToken()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var client = FFmpegClient.Create(new FFmpegOptions { MaxConcurrentProbes = 1 });
        await client.Probe.Raw.ExecuteStdOutAsync(["-version"], Stream.Null, async (output, ct) =>
        {
            await output.CopyToAsync(Stream.Null, ct);
            var check = client.CheckAvailabilityAsync(cancellationToken: caller.Token);
            Assert.False(check.IsCompleted);
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
            Assert.Equal(caller.Token, error.CancellationToken);
        }, cancellationToken: TestToken);
    }

    [Fact]
    public async Task FailedCommandRetainsExitCodeAndDiagnosticsAndIsRetried()
    {
        var process = new RecordingProcessExecutor { ExitCode = 7, StandardError = "failed" };
        var client = new FFmpegClient(
            () => new FFmpegExecutor(new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(10))),
            () => FFmpegClient.Create().Probe, null, null);
        var report = await client.CheckAvailabilityAsync(cancellationToken: TestToken);
        var error = Assert.IsType<ProcessExecutionResultException>(report.FFmpeg.Error);
        Assert.Equal(7, error.ExitCode);
        Assert.Equal("failed", error.Result.StandardError);
        Assert.True(report.FFprobe.IsAvailable);
        process.ExitCode = 0;
        process.StandardOutput = "ffmpeg version 7.1.5 Copyright";
        var retry = await client.CheckAvailabilityAsync(cancellationToken: TestToken);
        Assert.True(retry.IsAvailable);
        Assert.Equal("7.1.5", retry.FFmpeg.Version);
        Assert.Equal(2, process.Commands.Count);
    }

    [Fact]
    public async Task PreCancelledCheckDoesNotResolveTools()
    {
        var client = new FFmpegClient(() => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(), null, null);
        var cancelled = new CancellationToken(canceled: true);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CheckAvailabilityAsync(cancellationToken: cancelled));
        Assert.Equal(cancelled, error.CancellationToken);
    }

    [Fact]
    public async Task InvalidTimeoutRejectedBeforeDiscovery()
    {
        var client = FFmpegClient.Create();
        foreach (var limit in new[] { TimeSpan.Zero, Timeout.InfiniteTimeSpan, TimeSpan.MaxValue })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.CheckAvailabilityAsync(limit, TestToken));
    }
}
