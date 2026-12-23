using Sa.Classes;
using Sa.Outbox.Delivery;
using Sa.Outbox.Partitional;

namespace Sa.Outbox.Tests;

/// <summary>
/// Covers how <see cref="DeliveryProcessor"/> treats a failure coming out of
/// <see cref="IDeliveryTenant.ProcessInTenant{TMessage}"/>.
/// <para>
/// The one case that has to be absorbed is <see cref="LockRenewalException"/>. The renewer raises it
/// out of its own dispose, which happens after the batch has already been delivered and released —
/// the work is done and the lock is simply gone. Letting it escape aborted the tenant loop, voided
/// the counts already accumulated for the tenants processed before it, and surfaced at the scheduler
/// as a job error, so one tenant's lost lock failed the whole cycle for every tenant.
/// </para>
/// <para>
/// Everything else still has to propagate: an exception escaping the per-tenant pass comes from the
/// infrastructure under it (storage, batching, filter construction), and a cycle that swallowed
/// those would report an empty queue while nothing is being delivered at all.
/// </para>
/// </summary>
public class DeliveryProcessorTests
{
    private sealed class TestMessage { }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static OutboxConsumerSettings CreateSettings(
        int perTenantMaxDegreeOfParallelism = 1,
        int maxProcessingIterations = 1)
        => new OutboxConsumerSettings
        {
            ConsumerGroupId = "test-group",
            AsSingleton = false,
            Interval = TimeSpan.FromMinutes(1),
            InitialDelay = TimeSpan.Zero,
            ConcurrencyLimit = 1,
            MaxConcurrency = 1,
            MaxBatchSize = 16,
            MaxProcessingIterations = maxProcessingIterations,
            IterationDelay = TimeSpan.Zero,
            LockDuration = TimeSpan.FromSeconds(10),
            LockRenewal = TimeSpan.FromSeconds(3),
            LookbackInterval = TimeSpan.FromDays(7),
            MaxDeliveryAttempts = 3,
            BatchingWindow = TimeSpan.FromSeconds(3),
            PerTenantTimeout = TimeSpan.Zero,
            PerTenantMaxDegreeOfParallelism = perTenantMaxDegreeOfParallelism,
            Paused = false,
            Version = 0
        };

    private static DeliveryProcessor CreateProcessor(int[] tenantIds, Func<int, Task<int>> onProcess)
        => new(new FakeDeliveryTenant(onProcess), new FakeTenantProvider(tenantIds));

    private static Task<int> LoseLock(int _) =>
        throw new LockRenewalException("lost", new InvalidOperationException("storage is gone"));

    [Fact]
    public async Task LostLockOnOneTenantKeepsTheCountsOfTheOthers()
    {
        var processor = CreateProcessor([1, 2], tenantId => tenantId == 1 ? LoseLock(tenantId) : Task.FromResult(3));

        long processed = await processor.ProcessMessages<TestMessage>(CreateSettings(), TestToken);

        Assert.Equal(3, processed);
    }

    [Fact]
    public async Task LostLockOnEveryTenantIsReportedAsAnEmptyCycle()
    {
        var processor = CreateProcessor([1, 2], LoseLock);

        long processed = await processor.ProcessMessages<TestMessage>(CreateSettings(), TestToken);

        Assert.Equal(0, processed);
    }

    /// <summary>
    /// The parallel pass failed differently from the sequential one: the exception came out of the
    /// loop body, so it also stopped the tenants that were still in flight and voided their counts
    /// on top of breaking the cycle.
    /// </summary>
    [Fact]
    public async Task LostLockKeepsTheCountsOfTheOthersInTheParallelPass()
    {
        var processor = CreateProcessor([1, 2], tenantId => tenantId == 1 ? LoseLock(tenantId) : Task.FromResult(3));

        long processed = await processor.ProcessMessages<TestMessage>(
            CreateSettings(perTenantMaxDegreeOfParallelism: 2), TestToken);

        Assert.Equal(3, processed);
    }

    [Fact]
    public async Task StorageFailureStillFailsTheCycle()
    {
        var processor = CreateProcessor([1, 2], _ => throw new InvalidOperationException("storage is gone"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.ProcessMessages<TestMessage>(CreateSettings(), TestToken));

        Assert.Equal("storage is gone", ex.Message);
    }

    /// <summary>
    /// The parallel pass stops every other in-flight tenant on the first failure, so the escaping
    /// exception is the one the failing tenant raised — <c>Parallel.ForEachAsync</c> unwraps a
    /// single failure rather than wrapping it. Asserted, not assumed: the catch that keeps a lost
    /// lock local must not turn into one that also flattens the diagnostics of a real failure.
    /// </summary>
    [Fact]
    public async Task StorageFailureStillFailsTheCycleInTheParallelPass()
    {
        var processor = CreateProcessor([1, 2], _ => throw new InvalidOperationException("storage is gone"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.ProcessMessages<TestMessage>(
                CreateSettings(perTenantMaxDegreeOfParallelism: 2), TestToken));

        Assert.Equal("storage is gone", ex.Message);
    }

    /// <summary>
    /// A per-tenant timeout has always been absorbed as 0, and a lost lock has to be
    /// indistinguishable from it at this level — whether the lock is really gone is the renewer's
    /// knowledge to report, not the cycle's to re-derive.
    /// </summary>
    [Fact]
    public async Task TenantCancellationIsAbsorbedJustLikeALostLock()
    {
        var processor = CreateProcessor([1], _ => throw new OperationCanceledException());

        long processed = await processor.ProcessMessages<TestMessage>(CreateSettings(), TestToken);

        Assert.Equal(0, processed);
    }

    /// <summary>
    /// A stop is not a tenant that timed out: when the cycle's own token is cancelled, the
    /// cancellation must escape instead of being reported as an empty pass.
    /// </summary>
    [Fact]
    public async Task CallerCancellationIsNotAbsorbed()
    {
        using var cts = new CancellationTokenSource();

        var processor = CreateProcessor([1, 2], _ =>
        {
            cts.Cancel();
            return Task.FromCanceled<int>(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => processor.ProcessMessages<TestMessage>(CreateSettings(), cts.Token));
    }

    /// <summary>
    /// The parallel pass must not absorb the cycle's own cancellation either. The sequential case
    /// above has always rethrown; the parallel one used to catch <c>OperationCanceledException</c>
    /// and return the partial count, so a stop read as a completed run at the scheduler.
    /// </summary>
    [Fact]
    public async Task CallerCancellationIsNotAbsorbedInTheParallelPass()
    {
        using var cts = new CancellationTokenSource();

        var processor = CreateProcessor([1, 2], _ =>
        {
            cts.Cancel();
            return Task.FromCanceled<int>(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => processor.ProcessMessages<TestMessage>(
                CreateSettings(perTenantMaxDegreeOfParallelism: 2), cts.Token));
    }

    /// <summary>
    /// The sequential pass must not open another tenant's rent after the stop: the old loop walked
    /// every remaining tenant, each doing round trips against a cancelled token.
    /// </summary>
    [Fact]
    public async Task CancellationBetweenTenantsStopsTheSequentialPass()
    {
        using var cts = new CancellationTokenSource();
        int tenantsVisited = 0;

        var processor = CreateProcessor([1, 2, 3], _ =>
        {
            tenantsVisited++;
            cts.Cancel();
            return Task.FromResult(1); // keep the drain loop interested
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => processor.ProcessMessages<TestMessage>(CreateSettings(), cts.Token));

        Assert.Equal(1, tenantsVisited);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationDuringLastSuccessfulTenant_ThrowsWithCallerToken(int degree)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var processor = CreateProcessor([1], _ =>
        {
            cts.Cancel();
            return Task.FromResult(1);
        });
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => processor.ProcessMessages<TestMessage>(CreateSettings(degree), cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    public async Task PreCancelledEmptyCycle_ThrowsWithCallerToken(int size)
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var processor = CreateProcessor([], _ => Task.FromResult(0));
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            processor.ProcessMessages<TestMessage>(CreateSettings() with { MaxBatchSize = size }, cts.Token));
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    private sealed class FakeDeliveryTenant(Func<int, Task<int>> onProcess) : IDeliveryTenant
    {
        public Task<int> ProcessInTenant<TMessage>(
            int tenantId,
            OutboxConsumerSettings settings,
            CancellationToken cancellationToken)
            => onProcess(tenantId);
    }

    // NB: the namespace is Sa.Outbox.Partitional, with a doubled "ti" — folder and namespace
    // alike. Neither spelling contains the substring "Partial", so grepping for "Partial"
    // finds nothing here, which is a reliable way to waste an afternoon.
    private sealed class FakeTenantProvider(int[] tenantIds) : ITenantProvider
    {
        public ValueTask<int[]> GetTenantIdsAsync(CancellationToken cancellationToken) => ValueTask.FromResult(tenantIds);

        public ValueTask<int[]> GetTenantIdsAsync(string providerKey, CancellationToken cancellationToken)
            => ValueTask.FromResult(tenantIds);
    }
}
