using Sa.Media.FFmpeg.Services;

namespace Sa.Media.FFmpegTests;

public sealed class ProcessCompletionTests
{
    [Fact]
    public async Task AlreadyExited_CachedCompletionDoesNotRequeueInputCancellation()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        using var input = new CancellationTokenSource();
        List<Task> pending = [Task.CompletedTask, Task.CompletedTask];
        await ProcessExecutor.WaitForCompletionAsync(pending, Task.CompletedTask, input, limit.Token);
        Assert.True(input.IsCancellationRequested);
        Assert.Empty(pending);
    }

    [Fact]
    public async Task AlreadyExited_StillHonorsCancellationWhileDrainingCallback()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var input = new CancellationTokenSource();
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<Task> pending = [Task.CompletedTask, callback.Task];
        caller.CancelAfter(TimeSpan.FromSeconds(5));
        var drain = ProcessExecutor.WaitForCompletionAsync(pending, Task.CompletedTask, input, caller.Token);
        Assert.True(input.IsCancellationRequested);
        Assert.False(drain.IsCompleted);
        await caller.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain);
        Assert.Equal(caller.Token, error.CancellationToken);
        callback.SetResult();
    }
}
