using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using System.Diagnostics;
using System.Globalization;

namespace Sa.Media.FFmpegTests;

public sealed class ProcessLifecycleTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    // Identify the process by its own PID, not by name. exec preserves the shell's PID.
    private static ProcessStartInfo LongRunning() => OperatingSystem.IsWindows()
        ? new ProcessStartInfo("powershell.exe")
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "[Console]::WriteLine($PID); Start-Sleep 30" }
        }
        : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "echo $$; exec sleep 30" } };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InterruptedProcess_ExitsBeforeReturn(bool stream, bool timeout)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var started = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Capture(string line) => started.TrySetResult(Process.GetProcessById(int.Parse(line, CultureInfo.InvariantCulture)));

        var limit = TimeSpan.FromSeconds(timeout ? 3 : 15);
        var executor = IProcessExecutor.Default;
        Task run = stream
            ? executor.ExecuteStdOutAsync(LongRunning(), Stream.Null, async (output, ct) =>
            {
                using var reader = new StreamReader(output, leaveOpen: true);
                Capture(await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException());
                await output.CopyToAsync(Stream.Null, ct);
            }, limit, caller.Token)
            : executor.ExecuteAsync(LongRunning(), Capture, timeout: limit, cancellationToken: caller.Token);

        using var child = await started.Task.WaitAsync(limit, TestToken);
        try
        {
            if (timeout)
            {
                await Assert.ThrowsAsync<ProcessTimeoutException>(() => run);
            }
            else
            {
                await caller.CancelAsync();
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.Equal(caller.Token, error.CancellationToken);
            }

            Assert.True(child.HasExited, "The child was still running after the operation ended.");
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task InputFailure_IsNotTreatedAsEndOfFile()
    {
        using var input = new FailingSource(File.ReadAllBytes("./data/12345.wav"));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            FFmpegClient.Create().Encoder.ConvertStreamAsync(input, "wav",
                (output, ct) => output.CopyToAsync(Stream.Null, ct), options: new AudioConversionOptions(AudioOutputFormat.RawS16Le), cancellationToken: TestToken));
        Assert.Same(input.Error, error);
        Assert.True(input.CanRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallbackFailure_StopsAndJoinsInputCopy(bool cancelled)
    {
        using var source = new WaitingSource();
        var local = new CancellationToken(canceled: true);
        var failure = new InvalidDataException("consumer failed");
        try
        {
            var run = IProcessExecutor.Default.ExecuteStdOutAsync(LongRunning(), source, async (_, ct) =>
            {
                await source.Started.Task.WaitAsync(ct);
                if (cancelled) throw new OperationCanceledException(local);
                throw failure;
            }, TimeSpan.FromSeconds(10), TestToken);

            if (cancelled)
            {
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.Equal(local, error.CancellationToken);
            }
            else
            {
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidDataException>(() => run));
            }

            Assert.True(source.Stopped.Task.IsCompletedSuccessfully);
            Assert.True(source.CanRead);
        }
        finally
        {
            source.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task EarlyProcessExit_StopsPendingInput()
    {
        using var source = new WaitingSource();
        try
        {
            var operation = FFmpegClient.Create().Encoder.Raw.ExecuteStdOutAsync(["-version"], source,
                (output, ct) => output.CopyToAsync(Stream.Null, ct), TimeSpan.FromSeconds(20), cancellationToken: TestToken);
            await operation.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
            Assert.True(!source.Started.Task.IsCompleted || source.Stopped.Task.IsCompletedSuccessfully);
        }
        finally
        {
            source.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task SourceFailure_CancelsAndJoinsOutputCallback()
    {
        using var source = new WaitingSource();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("upstream");
        var run = IProcessExecutor.Default.ExecuteStdOutAsync(LongRunning(), source, async (_, ct) =>
        {
            await source.Started.Task.WaitAsync(ct);
            source.Release.SetException(failure);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                stopped.SetResult();
            }
        }, TimeSpan.FromSeconds(10), TestToken);

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => run));
        Assert.True(stopped.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Timeout_AfterChildExit_CancelsTheRemainingCallback()
    {
        var drained = false;
        await Assert.ThrowsAsync<ProcessTimeoutException>(() =>
            FFmpegClient.Create().Encoder.Raw.ExecuteStdOutAsync(["-version"], Stream.Null, async (output, ct) =>
            {
                await output.CopyToAsync(Stream.Null, ct);
                drained = true;
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }, TimeSpan.FromSeconds(2), cancellationToken: TestToken));
        Assert.True(drained);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidTimeout_IsRejectedBeforeStartingTheExecutable(bool stream)
    {
        var start = new ProcessStartInfo(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        var executor = IProcessExecutor.Default;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => stream
            ? executor.ExecuteStdOutAsync(start, Stream.Null, (_, _) => Task.CompletedTask, TimeSpan.MaxValue, TestToken)
            : executor.ExecuteAsync(start, timeout: TimeSpan.MaxValue, cancellationToken: TestToken));
    }

    [Fact]
    public async Task StartFailure_PreservesTheOperatingSystemError()
    {
        var start = new ProcessStartInfo(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        var error = await Assert.ThrowsAsync<ProcessStartException>(() =>
            IProcessExecutor.Default.ExecuteAsync(start, cancellationToken: TestToken));
        Assert.IsType<System.ComponentModel.Win32Exception>(error.InnerException);
    }

    [Fact]
    public void TimeoutOutsideTimerRange_FailsOptionsValidation()
    {
        using var provider = new ServiceCollection()
            .AddSaFFmpeg(b => b.Options(o => o.Configure(x => x.TimeoutSeconds = int.MaxValue)))
            .BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<FFmpegOptions>>().Value);
    }

    [Fact]
    public async Task SplitTimeout_IncludesProbe()
    {
        var channels = new PcmS16LeChannelManipulator(FFmpegClient.Create().Encoder, () => new SlowProbe());
        await Assert.ThrowsAsync<ProcessTimeoutException>(() => channels.SplitAsync("in.wav", "out.wav",
            new SplitOptions { Timeout = TimeSpan.FromMilliseconds(100) }, cancellationToken: TestToken));
    }

    private sealed class SlowProbe : IFFprobeExecutor
    {
        public IFFRawExecutor Raw => throw new NotSupportedException();

        public async Task<(int? channels, int? sampleRate)> GetChannelsAndSampleRateAsync(string filePath,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            throw new InvalidOperationException("The probe missed the deadline.");
        }

        public Task<MediaMetadata> GetFileMetadataAsync(string filePath, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MediaMetadata> GetStreamMetadataAsync(Stream audioStream, string inputFormat, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FailingSource(byte[] bytes) : MemoryStream
    {
        public IOException Error { get; } = new("read failed");

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), cancellationToken);
            throw Error;
        }
    }

    private sealed class WaitingSource : MemoryStream
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Stopped.TrySetResult();
            }
        }
    }
}
