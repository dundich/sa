using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Interceptors;
using System.Collections.Concurrent;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed class AccessLifetimeTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        private readonly ConcurrentBag<Timer> _timers = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan duration, bool fire = true)
        {
            _ticks += duration.Ticks;
            if (fire)
            {
                foreach (var timer in _timers) timer.Fire();
            }
        }

        private sealed class Timer(Clock clock, TimerCallback callback, object? state) : ITimer
        {
            private long _due = long.MaxValue;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks;
                return true;
            }

            public void Fire()
            {
                if (_due <= clock.GetTimestamp()) callback(state);
            }

            public void Dispose() => _due = long.MaxValue;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class TestPolicy : IStorageAuthorization, IStorageAccessRevocationAuthorization, IStorageAudit
    {
        public ConcurrentQueue<StorageAuditEvent> Events { get; } = new();
        public bool MayRevoke { get; set; }
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(true);
        public ValueTask<bool> CanRevokeAsync(Guid sessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult(MayRevoke);
        public void Record(StorageAuditEvent entry) => Events.Enqueue(entry);
    }

    private sealed class BlockRead : IDownloadInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<bool> CanDownloadAsync(IFileStorage storage, string fileId,
            Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return true;
        }

        public ValueTask AfterDownloadAsync(IFileStorage storage, string fileId, bool success, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;

        public ValueTask OnDownloadErrorAsync(IFileStorage storage, string fileId, Exception exception, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private static ServiceProvider Create(Clock clock, TestPolicy policy, BlockRead? block = null)
        => new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IStorageAuthorization>(policy)
            .AddSingleton<IStorageAccessRevocationAuthorization>(policy)
            .AddSingleton<IStorageAudit>(policy)
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage(b =>
            {
                b.UseTenancy(TenantMode.SingleTenant, 42).EnableAccess(TimeSpan.FromMinutes(2));
                if (block is not null) b.ConfigureInterceptors((_, c) => c.AddDownloadInterceptor(block));
            }).BuildServiceProvider(validateScopes: true);

    private static ValueTask<IStorageAccess> OpenAsync(IServiceScope scope)
        => scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read | List | Write | Delete).ForTenant(100, Write), TestToken);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expiry_RevokesReferencesAndIdsEvenIfTimerDelayed(bool fire)
    {
        var clock = new Clock();
        var policy = new TestPolicy();
        using var root = Create(clock, policy);
        using var scope = root.CreateScope();
        await using var access = await OpenAsync(scope);
        var file = access.ForTenant(42).GetBasket("docs").File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        Assert.Equal(clock.GetUtcNow().AddMinutes(2), access.ExpiresAt);
        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(TimeSpan.FromSeconds(1), access.Usage.RemainingTtl);
        Assert.True(await file.ExistsAsync(TestToken));
        clock.Advance(TimeSpan.FromSeconds(1), fire);
        Assert.Equal(TimeSpan.Zero, access.Usage.RemainingTtl);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.DeleteAsync(id, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.GetInfoAsync(TestToken));
        clock.Advance(TimeSpan.FromHours(1));
        await access.DisposeAsync();
        Assert.Equal(AccessSessionEndReason.Expired, Assert.Single(policy.Events, e => e.EndReason.HasValue).EndReason);
    }

    [Fact]
    public async Task ExternalRevocation_RequiresIndependentPermissionAndAffectsOnlyOneSession()
    {
        var policy = new TestPolicy();
        using var root = Create(new Clock(), policy);
        using var owner = root.CreateScope();
        using var control = root.CreateScope();
        await using var access = await OpenAsync(owner);
        await using var other = await OpenAsync(owner);
        var revoker = control.ServiceProvider.GetRequiredService<IStorageAccessRevoker>();
        var folder = access.ForTenant(42).GetBasket("docs").Folder();
        var id = (await folder.File("a").UploadAsync(Stream.Null, TestToken)).Id;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => revoker.RevokeAsync(access.SessionId, TestToken).AsTask());
        Assert.True(await access.ExistsAsync(id, TestToken));
        policy.MayRevoke = true;
        Assert.True(await revoker.RevokeAsync(access.SessionId, TestToken));
        Assert.False(await revoker.RevokeAsync(access.SessionId, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => folder.ListAsync(TestToken).ToListAsync(TestToken).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => access.GetInfoAsync(id, TestToken));
        Assert.True(await other.ExistsAsync(id, TestToken));
        Assert.Contains(policy.Events, e => e.SessionId == access.SessionId && e.EndReason == AccessSessionEndReason.Revoked);
        Assert.Contains(policy.Events, e => e.Operation == "revoke" && e.Outcome == StorageAuditOutcome.Denied);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    public async Task Revocation_CancelsInFlightFolderMoveAndRetainsUncommittedSources(bool expire, int parallelism)
    {
        var clock = new Clock();
        var policy = new TestPolicy { MayRevoke = true };
        var block = new BlockRead();
        using var root = Create(clock, policy, block);
        using var scope = root.CreateScope();
        await using var access = await OpenAsync(scope);
        var docs = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        await docs.UploadAsync("a", Stream.Null, TestToken);
        await docs.UploadAsync("b", Stream.Null, TestToken);
        var source = access.ForTenant(42).GetBasket("docs").Folder();
        var target = access.ForTenant(100).GetBasket("docs").Folder();
        var move = source.MoveToAsync(target, new BatchOptions { MaxDegreeOfParallelism = parallelism }, TestToken);
        await block.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        if (expire) clock.Advance(TimeSpan.FromMinutes(2));
        else await scope.ServiceProvider.GetRequiredService<IStorageAccessRevoker>().RevokeAsync(access.SessionId, TestToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.WaitAsync(TimeSpan.FromSeconds(5), TestToken));
        Assert.Equal(2, (await docs.ListAsync("", TestToken).ToListAsync(TestToken)).Count);
        Assert.Contains(policy.Events, e => e.Outcome == StorageAuditOutcome.Cancelled);
    }

    [Fact]
    public async Task CallerCancellation_PreservesTokenAndScopeExitRevokesSession()
    {
        var policy = new TestPolicy();
        using var root = Create(new Clock(), policy);
        using var scope = root.CreateScope();
        await using var access = await OpenAsync(scope);
        var file = access.ForTenant(42).GetBasket("docs").File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var operation = access.DownloadAsync(id, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), cts.Token);
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.True(await file.ExistsAsync(TestToken));
        scope.Dispose();
        Assert.Contains(policy.Events, e => e.EndReason == AccessSessionEndReason.ScopeEnded);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.DeleteAsync(TestToken));
    }

    [Fact]
    public async Task UncooperativeCallback_CannotReportSuccessAfterExpiration()
    {
        var clock = new Clock();
        using var root = Create(clock, new TestPolicy());
        using var scope = root.CreateScope();
        await using var access = await OpenAsync(scope);
        var file = access.ForTenant(42).GetBasket("docs").File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => access.DownloadAsync(id, (_, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(2), fire: false);
            return Task.CompletedTask;
        }, TestToken));
    }

    [Fact]
    public void InvalidTtl_IsRejectedAtRegistration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSaHybridFileStorage(
            b => b.EnableAccess(TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSaHybridFileStorage(
            b => b.EnableAccess(TimeSpan.MaxValue)));
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(180, 120)]
    public async Task RequestTtl_IsCappedByRegistration(int requested, int effective)
    {
        var clock = new Clock();
        using var root = Create(clock, new TestPolicy());
        using var scope = root.CreateScope();
        var request = new StorageAccessRequest().ForTenant(42, Read).WithTtl(TimeSpan.FromSeconds(requested));
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(request, TestToken);
        Assert.Equal(TimeSpan.FromSeconds(effective), access.Usage.RemainingTtl);
        clock.Advance(TimeSpan.FromSeconds(effective));
        Assert.Equal(TimeSpan.Zero, access.Usage.RemainingTtl);
        Assert.Throws<ObjectDisposedException>(() => access.GetBasket("docs"));
    }

    [Fact]
    public async Task ExpirationBetweenPages_DoesNotReleaseBufferedEntry()
    {
        var clock = new Clock();
        using var root = Create(clock, new TestPolicy());
        using var scope = root.CreateScope();
        await using var access = await OpenAsync(scope);
        var docs = access.GetBasket("docs");
        await docs.UploadAsync("a", Stream.Null, TestToken);
        await docs.UploadAsync("b", Stream.Null, TestToken);
        var pages = docs.Folder().EnumeratePagesAsync(new FolderQuery { PageSize = 1 }, TestToken);
        await using var iterator = pages.GetAsyncEnumerator(TestToken);
        Assert.True(await iterator.MoveNextAsync());
        clock.Advance(TimeSpan.FromMinutes(2), fire: false);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => iterator.MoveNextAsync().AsTask());
    }

    [Fact]
    public async Task IdleCursorExpiresIndependentlyOfSession()
    {
        var clock = new Clock();
        var policy = new TestPolicy();
        using var root = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IStorageAuthorization>(policy)
            .AddSingleton<IStorageAudit>(policy)
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage(b => b.EnableAccess()).BuildServiceProvider();
        using var scope = root.CreateScope();
        await using var access = await OpenAsync(scope);
        var folder = access.GetBasket("docs").Folder();
        await folder.File("a").UploadAsync(Stream.Null, TestToken);
        await folder.File("b").UploadAsync(Stream.Null, TestToken);
        var options = new FolderQuery { PageSize = 1 };
        var first = await folder.EnumeratePagesAsync(options, TestToken).FirstAsync(TestToken);
        Assert.NotNull(first.ContinuationToken);
        clock.Advance(TimeSpan.FromMinutes(3));
        var next = options with { ContinuationToken = first.ContinuationToken };
        await Assert.ThrowsAsync<InvalidOperationException>(() => folder.EnumeratePagesAsync(next, TestToken).FirstAsync(TestToken).AsTask());
        Assert.Null(access.Usage.RemainingTtl);
        Assert.True(await folder.File("b").ExistsAsync(TestToken));
    }
}
