using Microsoft.Extensions.Logging;
using System.ComponentModel;
using System.Diagnostics;

namespace Sa.Media.FFmpeg.Services;

internal sealed partial class ProcessExecutor(ILogger<ProcessExecutor>? logger = null) : IProcessExecutor
{
    public Task<int> ExecuteAsync(ProcessStartInfo startInfo,
        Action<string>? outputDataReceived = null, Action<string>? errorDataReceived = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        startInfo.RedirectStandardOutput = outputDataReceived != null;
        startInfo.RedirectStandardError = errorDataReceived != null;
        return ProcessDeadline.RunAsync(timeout, ct => RunAsync(startInfo, (process, tasks, token) =>
        {
            if (outputDataReceived != null)
                tasks.Add(ReadLinesAsync(process.StandardOutput, outputDataReceived, token));
            if (errorDataReceived != null)
                tasks.Add(ReadErrorAsync(process.StandardError, errorDataReceived, token));
        }, null, ct), () => Describe(startInfo), cancellationToken);
    }

    public Task<string> ExecuteStdOutAsync(ProcessStartInfo startInfo, Stream inputStream,
        Func<Stream, CancellationToken, Task> onOutput, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputStream);
        ArgumentNullException.ThrowIfNull(onOutput);
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        var error = new BoundedStringBuilder(IProcessExecutor.StandardErrorTailLimit);
        string DescribeFailure() => Describe(startInfo) + (error.Length > 0 ? $"{Environment.NewLine}{error}" : "");

        return ProcessDeadline.RunAsync(timeout, async ct =>
        {
            int code = await RunAsync(startInfo, (process, tasks, token) =>
            {
                tasks.Add(ReadErrorAsync(process.StandardError, error.Append, token));
                tasks.Add(ConsumeAsync(process.StandardOutput.BaseStream, onOutput, token));
            }, inputStream, ct).ConfigureAwait(false);
            if (code != 0)
            {
                throw new ProcessExecutionResultException(
                    new ProcessExecutionResult { ExitCode = code, StandardError = error.ToString() }, Describe(startInfo));
            }
            return error.ToString();
        }, DescribeFailure, cancellationToken);
    }

    internal static string Describe(ProcessStartInfo startInfo) =>
        string.IsNullOrEmpty(startInfo.Arguments) ? startInfo.FileName : $"{startInfo.FileName} {startInfo.Arguments}";

    private async Task<int> RunAsync(ProcessStartInfo startInfo,
        Action<Process, List<Task>, CancellationToken> read, Stream? input, CancellationToken ct)
    {
        // Let the coordinator cancel I/O asynchronously. A consumer's cancellation handler
        // may block and must never prevent the coordinator from killing the process.
        using var stop = new CancellationTokenSource();
        using var stopInput = input is null ? null : CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        using var process = new Process { StartInfo = startInfo };
        List<Task> pending = new(4);
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start()) throw new ProcessStartException($"Failed to start process: {Describe(startInfo)}");
        }
        catch (Win32Exception error)
        {
            throw new ProcessStartException($"Failed to start process: {startInfo.FileName}", error);
        }

        try
        {
            var exit = process.WaitForExitAsync(stop.Token);
            pending.Add(exit);
            if (input != null && stopInput != null)
                pending.Add(WriteInputAsync(input, process.StandardInput.BaseStream, stopInput.Token));
            read(process, pending, stop.Token);
            await WaitForCompletionAsync(pending, exit, stopInput, ct).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch
        {
            // Cancel cooperative callers, kill the tree to unblock pipe I/O, then observe every
            // outstanding task before releasing the process or returning the caller's stream.
            pending.Add(stop.CancelAsync());
            pending.Add(TerminateAsync(process));
            await DrainAsync(process, pending).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    internal static async Task WaitForCompletionAsync(List<Task> pending, Task exit,
        CancellationTokenSource? stopInput, CancellationToken ct)
    {
        // WhenAll alone can deadlock: a failed consumer may leave the child blocked writing stdout.
        while (pending.Count != 0)
        {
            ct.ThrowIfCancellationRequested();
            var finished = await Task.WhenAny(pending).WaitAsync(ct).ConfigureAwait(false);
            pending.Remove(finished);
            await finished.ConfigureAwait(false);
            if (finished == exit && stopInput != null)
            {
                // FFprobe may finish before consuming the entire source. Drain both outputs.
                // Both WaitForExitAsync and CancelAsync can return Task.CompletedTask.
                // Handle exit only once even if two entries share the same task instance.
                pending.Add(stopInput.CancelAsync());
                stopInput = null;
            }
        }
        ct.ThrowIfCancellationRequested();
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> receive, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            receive(line);
    }

    private static async Task ReadErrorAsync(StreamReader reader, Action<string> receive, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            receive(new string(buffer, 0, read));
    }

    private static async Task ConsumeAsync(Stream output, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await using (output.ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await consume(output, ct).ConfigureAwait(false);
        }
    }

    private static async Task WriteInputAsync(Stream source, Stream pipe, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                await source.CopyToAsync(new StandardInputSink(pipe), ct).ConfigureAwait(false);
            }
            catch (StandardInputSink.PipeClosedException)
            {
                // Only a failure writing to the child is benign. The exit code decides success.
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The child exited early, or the coordinator is already handling an interruption.
            }
        }
    }

    private async Task DrainAsync(Process process, List<Task> pending)
    {
        var drain = Task.WhenAll(pending);
        try
        {
            await drain.WaitAsync(TimeSpan.FromMilliseconds(Constants.ShutdownKillTimeoutMs))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!drain.IsCompleted)
            {
                int count = pending.Count(t => !t.IsCompleted);
                if (logger != null)
                    Log.ShutdownDelayed(logger, process.Id, count);
                else
                    Trace.TraceWarning($"Process {process.Id} shutdown delayed. Still waiting for {count} tasks.");
            }
        }
        finally
        {
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task TerminateAsync(Process process)
    {
        try
        {
            if (process.HasExited) return;
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (NotSupportedException)
            {
                process.Kill();
            }

            using var limit = new CancellationTokenSource(Constants.ShutdownKillTimeoutMs);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // The child exited between the check and Kill.
        }
        catch (OperationCanceledException)
        {
            if (logger != null) Log.ProcessDidNotTerminate(logger);
        }
        catch (Exception ex)
        {
            if (logger != null) Log.ProcessTerminationFailed(logger, ex);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 2101, Level = LogLevel.Warning, Message = "Process did not terminate after Kill().")]
        public static partial void ProcessDidNotTerminate(ILogger logger);

        [LoggerMessage(EventId = 2102, Level = LogLevel.Warning, Message = "Process {ProcessId} shutdown delayed. Still waiting for {PendingTasks} tasks.")]
        public static partial void ShutdownDelayed(ILogger logger, int processId, int pendingTasks);

        [LoggerMessage(EventId = 2103, Level = LogLevel.Error, Message = "Unexpected error during process termination.")]
        public static partial void ProcessTerminationFailed(ILogger logger, Exception exception);
    }
}
