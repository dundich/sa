using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage;

internal sealed partial class AccessSession
{
    internal async IAsyncEnumerable<T> StreamAsync<T>(int tenant, string basket, string prefix,
        IAsyncEnumerable<T> entries, [EnumeratorCancellation] CancellationToken ct)
    {
        const StoragePermissions permission = StoragePermissions.List;
        ct.ThrowIfCancellationRequested();
        Demand(tenant, permission, "enumerate", basket, prefix);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        var outcome = StorageAuditOutcome.Succeeded;
        bool started = false;
        try
        {
            await using var iterator = entries.GetAsyncEnumerator(linked.Token);
            while (await NextAsync().ConfigureAwait(false))
                yield return iterator.Current;

            async ValueTask<bool> NextAsync()
            {
                try
                {
                    if (!started)
                    {
                        Budget.StartOperation();
                        started = true;
                    }
                    EnsureActive();
                    linked.Token.ThrowIfCancellationRequested();
                    bool more = await iterator.MoveNextAsync().ConfigureAwait(false);
                    linked.Token.ThrowIfCancellationRequested();
                    EnsureActive();
                    return more;
                }
                catch (Exception ex)
                {
                    outcome = Failure(ex);
                    ct.ThrowIfCancellationRequested();
                    throw;
                }
            }
        }
        finally
        {
            Record("enumerate", outcome, tenant, permission, basket, prefix);
        }
    }
}
