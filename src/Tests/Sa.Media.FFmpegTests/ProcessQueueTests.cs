using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using System.ComponentModel.DataAnnotations;

namespace Sa.Media.FFmpegTests;

public sealed class ProcessQueueTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private static FFmpegOptions Single => new()
    {
        MaxConcurrentConversions = 1,
        MaxConcurrentProbes = 1,
        MaxQueuedProcesses = 1,
        QueueTimeout = Timeout.InfiniteTimeSpan
    };

    [Theory]
    [InlineData(0, 1, 0, 1)]
    [InlineData(1, -1, 0, 1)]
    [InlineData(1, 1, -1, 1)]
    [InlineData(1, 1, 0, -2)]
    [InlineData(1, 1, 0, 2147483648L)]
    public void InvalidSettings_FailInBothModes(int conversions, int probes, int waiting, long milliseconds)
    {
        void Configure(FFmpegOptions settings)
        {
            settings.MaxConcurrentConversions = conversions;
            settings.MaxConcurrentProbes = probes;
            settings.MaxQueuedProcesses = waiting;
            settings.QueueTimeout = TimeSpan.FromMilliseconds(milliseconds);
        }
        var options = new FFmpegOptions();
        Configure(options);
        Assert.Throws<ValidationException>(() => FFmpegClient.Create(options));
        using var provider = new ServiceCollection().AddSaFFmpeg(b => b.Configure(Configure)).BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<FFmpegOptions>>().Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RawAndTypedShareCapacity_QueuesAreIndependent(bool probe)
    {
        using var provider = new ServiceCollection().AddSaFFmpeg(b => b.Configure(o =>
        {
            o.MaxConcurrentConversions = o.MaxConcurrentProbes = o.MaxQueuedProcesses = 1;
            o.QueueTimeout = Timeout.InfiniteTimeSpan;
        })).BuildServiceProvider();
        var client = provider.GetRequiredService<FFmpegClient>();
        var raw = probe ? client.Probe.Raw : client.Encoder.Raw;
        var other = probe ? client.Encoder.Raw : client.Probe.Raw;
        var hold = new BlockedOutput();
        var running = hold.RunAsync(raw, TestToken);
        try
        {
            await hold.Started.Task.WaitAsync(Limit, TestToken);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            Task waiting = probe
                ? provider.GetRequiredService<IFFprobeExecutor>().GetAudioInfoAsync("./data/12345.wav", cancellationToken: caller.Token)
                : provider.GetRequiredService<IFFmpegExecutor>().GetVersionAsync(caller.Token);
            Assert.False(waiting.IsCompleted);
            await Assert.ThrowsAsync<ProcessQueueFullException>(() => raw.ExecuteAsync(["-version"], cancellationToken: TestToken));
            Assert.Equal(0, (await other.ExecuteAsync(["-version"], cancellationToken: TestToken).WaitAsync(Limit, TestToken)).ExitCode);
            await caller.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            Assert.Equal(caller.Token, error.CancellationToken);
            var next = raw.ExecuteAsync(["-version"], cancellationToken: TestToken);
            Assert.False(next.IsCompleted);
            hold.Release.TrySetResult();
            Assert.Equal(0, (await next.WaitAsync(Limit, TestToken)).ExitCode);
        }
        finally
        {
            hold.Release.TrySetResult();
            await running;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task QueueTimeout_LeavesSourceUntouchedAndReclaimsPlace(int delay)
    {
        var client = FFmpegClient.Create(Single with { QueueTimeout = TimeSpan.FromMilliseconds(delay) });
        var hold = new BlockedOutput();
        var running = hold.RunAsync(client.Encoder.Raw, TestToken);
        try
        {
            await hold.Started.Task.WaitAsync(Limit, TestToken);
            using var input = new MemoryStream([1, 2]);
            await Assert.ThrowsAsync<ProcessQueueTimeoutException>(() => client.Encoder.ConvertStreamAsync(input, "wav",
                (_, _) => throw new InvalidOperationException(), cancellationToken: TestToken));
            Assert.Equal(0, input.Position);
            await Assert.ThrowsAsync<ProcessQueueTimeoutException>(() => client.Encoder.GetVersionAsync(TestToken));
            Assert.NotEmpty(await FFmpegClient.Create(Single).Encoder.GetVersionAsync(TestToken));
        }
        finally
        {
            hold.Release.TrySetResult();
            await running;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SplitDeadline_CoversBothQueues_AndSingleSlotWorks(bool probe)
    {
        using var work = new TempDirectory();
        var client = FFmpegClient.Create(Single);
        var hold = new BlockedOutput();
        var running = hold.RunAsync(probe ? client.Probe.Raw : client.Encoder.Raw, TestToken);
        var output = work.Combine("split.wav");
        try
        {
            await hold.Started.Task.WaitAsync(Limit, TestToken);
            await Assert.ThrowsAsync<ProcessTimeoutException>(() => client.Channels.SplitAsync("./data/12345.wav",
                output, new SplitOptions { Timeout = TimeSpan.FromMilliseconds(500) }, TestToken));
            Assert.Empty(Directory.GetFiles(work.Path));
        }
        finally
        {
            hold.Release.TrySetResult();
            await running;
        }

        Assert.NotEmpty(await client.Channels.SplitAsync("./data/12345.wav", output,
            new SplitOptions { Timeout = Limit }, TestToken));
    }

    [Fact]
    public async Task DelayedShutdown_LogsOnceAndRetainsSlotUntilCallbackReturns()
    {
        var logger = new WarningLogger();
        using var provider = new ServiceCollection().AddSingleton<ILogger<ProcessExecutor>>(logger)
            .AddSaFFmpeg(b => b.Configure(o =>
            {
                o.MaxConcurrentConversions = 1;
                o.MaxQueuedProcesses = 0;
            })).BuildServiceProvider();
        var encoder = provider.GetRequiredService<IFFmpegExecutor>();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var hold = new BlockedOutput();
        var running = hold.RunAsync(encoder.Raw, caller.Token);
        try
        {
            await hold.Started.Task.WaitAsync(Limit, TestToken);
            await caller.CancelAsync();
            await logger.Warning.Task.WaitAsync(Limit, TestToken);
            Assert.False(running.IsCompleted);
            await Assert.ThrowsAsync<ProcessQueueFullException>(() => encoder.GetVersionAsync(TestToken));
        }
        finally
        {
            hold.Release.TrySetResult();
        }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.NotEmpty(await encoder.GetVersionAsync(TestToken));
        Assert.Equal(1, logger.Count);
    }

    [Fact]
    public async Task TwoSlots_AdmitTwoCommands_AndReleaseAfterFailure()
    {
        var raw = FFmpegClient.Create(Single with { MaxConcurrentConversions = 2, MaxQueuedProcesses = 0 }).Encoder.Raw;
        var hold = new BlockedOutput();
        var running = hold.RunAsync(raw, TestToken);
        try
        {
            await hold.Started.Task.WaitAsync(Limit, TestToken);
            await Assert.ThrowsAsync<ProcessStartException>(() => raw.ExecuteAsync(["-version"],
                configure: info => info.FileName = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                cancellationToken: TestToken));
            await Assert.ThrowsAsync<IOException>(() => raw.ExecuteStdOutAsync(["-version"], Stream.Null,
                (_, _) => throw new IOException("consumer failed"), cancellationToken: TestToken));
            Assert.Equal(0, (await raw.ExecuteAsync(["-version"], cancellationToken: TestToken)).ExitCode);
        }
        finally
        {
            hold.Release.TrySetResult();
            await running;
        }
    }

    private sealed class BlockedOutput
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task RunAsync(IFFRawExecutor raw, CancellationToken cancellationToken)
            => raw.ExecuteStdOutAsync(["-version"], Stream.Null, async (output, ct) =>
            {
                await output.CopyToAsync(Stream.Null, ct);
                Started.TrySetResult();
                await Release.Task.WaitAsync(Limit, TestToken);
            }, Limit, cancellationToken: cancellationToken);
    }

    private sealed class WarningLogger : ILogger<ProcessExecutor>
    {
        internal TaskCompletionSource Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 2102 && logLevel == LogLevel.Warning)
            {
                Count++;
                Warning.TrySetResult();
            }
        }
    }
}
