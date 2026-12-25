namespace Sa.Utils.WorkQueue;

public sealed partial class SaWorkChannel<TInput, TResult>
{
    // Only the winner of the start/abandon race can access the input. A buffered
    // request can therefore be cancelled while the last reader is paused.
    private sealed class Request(TInput input, CancellationToken caller)
    {
        private int _claimed;
        internal TInput Input { get; private set; } = input;
        internal TaskCompletionSource<TResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Operation { get; set; } = Task.CompletedTask;
        internal CancellationTokenSource? Deadline { get; set; }

        internal bool TryStart()
        {
            if (caller.IsCancellationRequested || Deadline?.IsCancellationRequested == true)
            {
                CancelWait();
                return false;
            }
            if (!TryClaim()) return false;
            Deadline?.CancelAfter(Timeout.InfiniteTimeSpan);
            return true;
        }

        private bool TryClaim() => Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;

        private bool TryAbandon()
        {
            if (!TryClaim()) return false;
            Input = default!;
            return true;
        }

        internal void CancelWait()
        {
            if (!TryAbandon()) return;
            if (caller.IsCancellationRequested)
                Completion.TrySetCanceled(caller);
            else
                Completion.TrySetException(new TimeoutException("Work did not start before the deadline."));
        }

        internal void Reject(Exception error)
        {
            if (error is OperationCanceledException)
                CancelWait();
            else if (TryAbandon())
                Completion.TrySetException(error);
        }

        internal void StopWaiting()
        {
            if (TryAbandon()) Completion.TrySetCanceled(caller.IsCancellationRequested ? caller : new CancellationToken(true));
        }

        internal void FinishShutdown()
        {
            if (!Completion.Task.IsCompleted)
                Completion.TrySetException(new TimeoutException("Shutdown timed out. The processor may still be running."));
        }

        internal void OnStatus(SaWorkResult result)
        {
            if (result.Status is SaWorkStatus.Running or SaWorkStatus.Completed) return;
            if (result.Error is OperationCanceledException cancellation)
                Completion.TrySetCanceled(caller.IsCancellationRequested ? caller : cancellation.CancellationToken);
            else if (result.Error is { } error)
                Completion.TrySetException(error);
            else
                StopWaiting();
        }
    }
}
