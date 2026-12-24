using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Interceptors;
using System.Collections.Concurrent;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed class AdminLifetimeTests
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

    private sealed class Access : IStorageAdminAuthorization, IStorageAdminRevocationAuthorization, IStorageAdminAudit
    {
        public ConcurrentQueue<AdminAuditEvent> Events { get; } = new();
        public bool MayRevoke { get; set; }
        public ValueTask<bool> AuthorizeAsync(int tenantId, StoragePermissions permissions, CancellationToken cancellationToken)
            => ValueTask.FromResult(true);
        public ValueTask<bool> CanRevokeAsync(Guid sessionId, CancellationToken cancellationToken)
            => ValueTask.FromResult(MayRevoke);
        public void Record(AdminAuditEvent entry) => Events.Enqueue(entry);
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

    private static ServiceProvider Create(Clock clock, Access access, BlockRead? block = null)
        => new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<IStorageAdminAuthorization>(access)
            .AddSingleton<IStorageAdminRevocationAuthorization>(access)
            .AddSingleton<IStorageAdminAudit>(access)
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "docs" })
            .AddSaHybridFileStorage(b =>
            {
                b.UseTenancy(TenantMode.SingleTenant, 42).EnableTenantAdmin(TimeSpan.FromMinutes(2));
                if (block is not null) b.ConfigureInterceptors((_, c) => c.AddDownloadInterceptor(block));
            }).BuildServiceProvider(validateScopes: true);

    private static ValueTask<IHybridFileStorageAdmin> OpenAsync(IServiceScope scope)
        => scope.ServiceProvider.GetRequiredService<IHybridFileStorageAdminFactory>().CreateAsync(
            new AdminAccessRequest().ForTenant(42, Read | List | Write | Delete).ForTenant(100, Write), TestToken);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expiry_RevokesReferencesAndIdsEvenIfTimerDelayed(bool fire)
    {
        var clock = new Clock();
        var access = new Access();
        using var root = Create(clock, access);
        using var scope = root.CreateScope();
        await using var admin = await OpenAsync(scope);
        var file = admin.ForTenant(42).GetBasket("docs").File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        Assert.Equal(clock.GetUtcNow().AddMinutes(2), admin.ExpiresAt);
        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.True(await file.ExistsAsync(TestToken));
        clock.Advance(TimeSpan.FromSeconds(1), fire);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => admin.DeleteAsync(id, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.GetInfoAsync(TestToken));
        clock.Advance(TimeSpan.FromHours(1));
        await admin.DisposeAsync();
        Assert.Equal(AdminSessionEndReason.Expired, Assert.Single(access.Events, e => e.EndReason.HasValue).EndReason);
    }

    [Fact]
    public async Task ExternalRevocation_RequiresIndependentPermissionAndAffectsOnlyOneSession()
    {
        var access = new Access();
        using var root = Create(new Clock(), access);
        using var owner = root.CreateScope();
        using var control = root.CreateScope();
        await using var admin = await OpenAsync(owner);
        await using var other = await OpenAsync(owner);
        var revoker = control.ServiceProvider.GetRequiredService<IHybridFileStorageAdminRevoker>();
        var folder = admin.ForTenant(42).GetBasket("docs").Folder();
        var id = (await folder.File("a").UploadAsync(Stream.Null, TestToken)).Id;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => revoker.RevokeAsync(admin.SessionId, TestToken).AsTask());
        Assert.True(await admin.ExistsAsync(id, TestToken));
        access.MayRevoke = true;
        Assert.True(await revoker.RevokeAsync(admin.SessionId, TestToken));
        Assert.False(await revoker.RevokeAsync(admin.SessionId, TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => folder.ListAsync(TestToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => admin.GetInfoAsync(id, TestToken));
        Assert.True(await other.ExistsAsync(id, TestToken));
        Assert.Contains(access.Events, e => e.SessionId == admin.SessionId && e.EndReason == AdminSessionEndReason.Revoked);
        Assert.Contains(access.Events, e => e.Operation == "revoke" && e.Outcome == AdminAuditOutcome.Denied);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 4)]
    public async Task Revocation_CancelsInFlightFolderMoveAndRetainsUncommittedSources(bool expire, int parallelism)
    {
        var clock = new Clock();
        var access = new Access { MayRevoke = true };
        var block = new BlockRead();
        using var root = Create(clock, access, block);
        using var scope = root.CreateScope();
        await using var admin = await OpenAsync(scope);
        var docs = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>().GetBasket("docs");
        await docs.UploadAsync("a", Stream.Null, TestToken);
        await docs.UploadAsync("b", Stream.Null, TestToken);
        var source = admin.ForTenant(42).GetBasket("docs").Folder();
        var target = admin.ForTenant(100).GetBasket("docs").Folder();
        var move = source.MoveToAsync(target, new BatchOptions { MaxDegreeOfParallelism = parallelism }, TestToken);
        await block.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        if (expire) clock.Advance(TimeSpan.FromMinutes(2));
        else await scope.ServiceProvider.GetRequiredService<IHybridFileStorageAdminRevoker>().RevokeAsync(admin.SessionId, TestToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.WaitAsync(TimeSpan.FromSeconds(5), TestToken));
        Assert.Equal(2, (await docs.ListAsync("", TestToken)).Count);
        Assert.Contains(access.Events, e => e.Outcome == AdminAuditOutcome.Cancelled);
    }

    [Fact]
    public async Task CallerCancellation_PreservesTokenAndScopeExitRevokesSession()
    {
        var access = new Access();
        using var root = Create(new Clock(), access);
        using var scope = root.CreateScope();
        await using var admin = await OpenAsync(scope);
        var file = admin.ForTenant(42).GetBasket("docs").File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var operation = admin.DownloadAsync(id, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token), cts.Token);
        await cts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.True(await file.ExistsAsync(TestToken));
        scope.Dispose();
        Assert.Contains(access.Events, e => e.EndReason == AdminSessionEndReason.ScopeEnded);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => file.DeleteAsync(TestToken));
    }

    [Fact]
    public async Task UncooperativeCallback_CannotReportSuccessAfterExpiration()
    {
        var clock = new Clock();
        using var root = Create(clock, new Access());
        using var scope = root.CreateScope();
        await using var admin = await OpenAsync(scope);
        var file = admin.ForTenant(42).GetBasket("docs").File("a");
        var id = (await file.UploadAsync(Stream.Null, TestToken)).Id;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admin.DownloadAsync(id, (_, _) =>
        {
            clock.Advance(TimeSpan.FromMinutes(2), fire: false);
            return Task.CompletedTask;
        }, TestToken));
    }

    [Fact]
    public void InvalidTtl_IsRejectedAtRegistration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSaHybridFileStorage(
            b => b.EnableTenantAdmin(TimeSpan.Zero)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddSaHybridFileStorage(
            b => b.EnableTenantAdmin(TimeSpan.MaxValue)));
    }
}
