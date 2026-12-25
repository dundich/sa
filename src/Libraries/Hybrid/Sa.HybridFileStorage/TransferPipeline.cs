using Sa.HybridFileStorage.Domain;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Sa.HybridFileStorage;

internal sealed record TransferTarget(string Basket, UploadFileInput Input, bool Move);

internal sealed class TransferPipeline(HybridFileStorage storage, TransferOptions options, Func<FileId, TransferTarget> target)
{
    internal async Task<TransferResult> SingleAsync(FileId id, FileMetadata? metadata, CancellationToken ct)
    {
        options.Validate();
        var meter = new TransferMeter(options, 1);
        var result = await ExecuteAsync(id, meter, metadata, ct).ConfigureAwait(false);
        meter.Complete(id);
        return result;
    }

    private async Task<TransferResult> ExecuteAsync(FileId id, TransferMeter meter, FileMetadata? metadata, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = options.OperationTimeout.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        if (options.OperationTimeout is { } duration) timeout?.CancelAfter(duration);
        try
        {
            var operation = new TransferOperation(storage, id, target(id), options, meter, metadata);
            return await operation.RunAsync(timeout?.Token ?? ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested || timeout?.IsCancellationRequested == true)
            {
                Exception failure = ct.IsCancellationRequested
                    ? new OperationCanceledException(ex.Message, ex, ct)
                    : new TimeoutException("File transfer timed out.", ex);
                if (ex.Data["Destination"] is StorageResult copy) failure.Data["Destination"] = copy;
                throw failure;
            }
            throw;
        }
    }

    internal async Task<BatchResult<StorageResult>> CollectAsync(IAsyncEnumerable<FileId> source, CancellationToken ct)
    {
        options.Validate();
        var watch = Stopwatch.StartNew();
        storage.Access?.EnsureActive();
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(ct, storage.Access?.StopToken ?? CancellationToken.None);
        List<FileId> files;
        try
        {
            files = await source.ToListAsync(preparation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        FileTransfers.EnsureUnique(files);
        List<StorageResult> successes = [];
        List<BatchError> failures = [];
        var indices = files.Select((key, index) => (key, index)).ToDictionary(x => x.key, x => x.index);
        long bytes = 0;
        int processed = 0;
        await foreach (var item in StreamAsync(files.ToAsyncEnumerable(), files.Count, ct).ConfigureAwait(false))
        {
            processed++;
            bytes += item.BytesTransferred;
            if (item.Error != null) failures.Add(new(item.FileId, item.Error, indices[item.FileId]));
            else if (item.Destination != null) successes.Add(item.Destination);
        }
        return new()
        {
            Succeeded = successes.AsReadOnly(),
            Failed = failures.AsReadOnly(),
            Summary = new(files.Count, processed, successes.Count, failures.Count,
                files.Count - successes.Count - failures.Count, bytes, watch.Elapsed)
        };
    }

    internal async IAsyncEnumerable<TransferResult> StreamAsync(IAsyncEnumerable<FileId> source, int? total,
        [EnumeratorCancellation] CancellationToken ct)
    {
        options.Validate();
        storage.Access?.EnsureActive();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, storage.Access?.StopToken ?? CancellationToken.None);
        var results = Channel.CreateBounded<TransferResult>(options.BufferCapacity);
        var producer = ProduceAsync(source, results.Writer, total, stop.Token);
        try
        {
            await foreach (var item in results.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                stop.Token.ThrowIfCancellationRequested();
                yield return item;
            }
        }
        finally
        {
            bool cancelledHere = !stop.IsCancellationRequested && !producer.IsCompleted;
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancelledHere || ct.IsCancellationRequested || storage.Access?.StopToken.IsCancellationRequested == true)
            {
                ct.ThrowIfCancellationRequested();
                storage.Access?.EnsureActive();
            }
        }
    }

    private async Task ProduceAsync(IAsyncEnumerable<FileId> source, ChannelWriter<TransferResult> writer, int? total, CancellationToken ct)
    {
        var meter = new TransferMeter(options, total);
        int failed = 0;

        async IAsyncEnumerable<FileId> UntilFailure([EnumeratorCancellation] CancellationToken token = default)
        {
            await using var iterator = source.GetAsyncEnumerator(token);
            while (Volatile.Read(ref failed) == 0 && await iterator.MoveNextAsync().ConfigureAwait(false))
            {
                if (Volatile.Read(ref failed) != 0) yield break;
                yield return iterator.Current;
            }
        }

        var parallel = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = options.MaxDegreeOfParallelism };
        try
        {
            await Parallel.ForEachAsync(UntilFailure(ct), parallel, async (id, token) =>
            {
                TransferResult result;
                try
                {
                    result = await ExecuteAsync(id, meter, null, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    if (!options.ContinueOnError) Interlocked.Exchange(ref failed, 1);
                    result = new(id, ex.Data["Destination"] as StorageResult, 0, Error: ex);
                }
                meter.Complete(id);
                await writer.WriteAsync(result, token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (failed == 0) meter.Finish();
        }
        finally
        {
            writer.TryComplete();
        }
    }
}
