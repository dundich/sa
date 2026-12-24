using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Partitional.PostgreSql;
using Sa.Partitional.PostgreSql.Migration;

namespace Sa.Partitional.PostgreSqlTests.Migration;

public class PartMigrationServiceTests
{
    /// <summary>
    /// Records what the service handed down and lets the test control when a run finishes.
    /// </summary>
    private sealed class FakeRepository : IPartRepository
    {
        public Func<CancellationToken, Task<int>> OnMigrate { get; set; } = _ => Task.FromResult(1);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// The token the service passed into the repository - the same token that reaches user
        /// IPartTableMigrationSupport.GetParts code.
        /// </summary>
        public CancellationToken RepositoryToken { get; private set; }

        public Task<int> MigrateAsync(DateTimeOffset[] dates, CancellationToken cancellationToken = default)
        {
            RepositoryToken = cancellationToken;
            Started.TrySetResult();

            return OnMigrate(cancellationToken);
        }

        public Task<int> MigrateAsync(DateTimeOffset[] dates, Func<string, Task<StrOrNum[][]>> resolve, CancellationToken cancellationToken = default)
            => MigrateAsync(dates, cancellationToken);

        public Task<int> CreatePartAsync(string tableName, DateTimeOffset? date, StrOrNum[] partValues, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<List<PartByRangeInfo>> GetPartsFromDateAsync(string tableName, DateTimeOffset fromDate, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<List<PartByRangeInfo>> GetPartsToDateAsync(string tableName, DateTimeOffset toDate, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> DropPartsToDateAsync(string tableName, DateTimeOffset toDate, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> ArchivePartsToDateAsync(string tableName, DateTimeOffset toDate, string archiveSchemaName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> ArchivePartsToDateAsync(string tableName, DateTimeOffset toDate, string archiveSchemaName, ArchiveCollisionMode collisionMode, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<int> PruneEmptyListPartsAsync(string tableName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static PartMigrationService Create(
        FakeRepository repository,
        TimeSpan? runTimeout = null,
        TimeSpan? waitTimeout = null,
        ILogger<PartMigrationService>? logger = null)
        => new(
            repository,
            TimeProvider.System,
            new PartitionMigrationSettings
            {
                ForwardDays = 1,
                RunTimeout = runTimeout ?? TimeSpan.FromSeconds(10),
                WaitMigrationTimeout = waitTimeout ?? TimeSpan.FromMilliseconds(200)
            },
            logger ?? NullLogger<PartMigrationService>.Instance);

    [Fact]
    public async Task Migrate_ReturnsTheStatementCount_AndSignalsOnMigrated()
    {
        FakeRepository repository = new();
        using PartMigrationService service = Create(repository);

        PartitionMigrationResult result = await service.MigrateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new PartitionMigrationResult(PartitionMigrationStatus.Completed, 1), result);
        Assert.True(service.OnMigrated.IsCancellationRequested);

        // Already migrated, so waiting is a no-op.
        IPartitionMigrationService sut = service;
        Assert.True(await sut.WaitMigrationAsync(TimeSpan.Zero, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Migrate_GivesTheRepositoryItsOwnToken_NotTheCallers()
    {
        FakeRepository repository = new();
        using PartMigrationService service = Create(repository);
        using CancellationTokenSource callerCts = new();

        await service.MigrateAsync(callerCts.Token);

        Assert.True(repository.RepositoryToken.CanBeCanceled);
        Assert.NotEqual(callerCts.Token, repository.RepositoryToken);
    }

    [Fact]
    public async Task Migrate_PropagatesCallerCancellationDuringWindowMigration()
    {
        FakeRepository repository = new()
        {
            OnMigrate = async ct => { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return 1; }
        };
        using PartMigrationService service = Create(repository);
        using CancellationTokenSource callerCts = new();
        var run = service.MigrateAsync(callerCts.Token);
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await callerCts.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(callerCts.Token, error.CancellationToken);
        Assert.False(service.OnMigrated.IsCancellationRequested);
    }

    [Fact]
    public async Task Migrate_ReturnsTimedOut_WhenTheOwnDeadlineElapses()
    {
        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 1;
            }
        };

        using PartMigrationService service = Create(repository, runTimeout: TimeSpan.FromMilliseconds(200));

        Assert.Equal(PartitionMigrationStatus.TimedOut, (await service.MigrateAsync(TestContext.Current.CancellationToken)).Status);
        Assert.False(service.OnMigrated.IsCancellationRequested);
    }

    [Fact]
    public async Task Migrate_SkipsTheTick_WhenTheLockIsBusy()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await gate.Task.WaitAsync(ct);
                return 1;
            }
        };

        using PartMigrationService service = Create(repository);

        Task<PartitionMigrationResult> first = service.MigrateAsync(TestContext.Current.CancellationToken);
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // The second tick is skipped, not queued behind the first one.
        Assert.Equal(PartitionMigrationStatus.Busy, (await service.MigrateAsync(TestContext.Current.CancellationToken)).Status);

        gate.SetResult();

        Assert.Equal(1, (await first).ExecutedBatches);
    }

    [Fact]
    public async Task Migrate_WithDates_IsSerializedAgainstTheBackgroundRun()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await gate.Task.WaitAsync(ct);
                return 1;
            }
        };

        using PartMigrationService service = Create(repository);

        Task<PartitionMigrationResult> manual = service.MigrateAsync([DateTimeOffset.UnixEpoch], TestContext.Current.CancellationToken);
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // The manual overload used to bypass the lock entirely and run beside the background job.
        Assert.Equal(PartitionMigrationStatus.Busy, (await service.MigrateAsync(TestContext.Current.CancellationToken)).Status);

        gate.SetResult();

        Assert.Equal(1, (await manual).ExecutedBatches);
    }

    [Fact]
    public async Task WaitMigration_PropagatesCallerCancellation()
    {
        using PartMigrationService service = Create(new FakeRepository());
        IPartitionMigrationService sut = service;
        using var caller = new CancellationTokenSource();
        var wait = sut.WaitMigrationAsync(Timeout.InfiniteTimeSpan, caller.Token);
        await caller.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(caller.Token, error.CancellationToken);
    }

    [Fact]
    public async Task WaitMigration_ReturnsFalse_WhenTheDeadlineElapses()
    {
        FakeRepository repository = new();
        using PartMigrationService service = Create(repository);

        IPartitionMigrationService sut = service;

        bool completed = await sut.WaitMigrationAsync(
            TimeSpan.FromMilliseconds(100),
            TestContext.Current.CancellationToken);

        Assert.False(completed);
    }

    [Fact]
    public async Task WaitMigration_ReturnsTrue_WhenMigrationCompletesWhileWaiting()
    {
        FakeRepository repository = new();
        using PartMigrationService service = Create(repository);

        IPartitionMigrationService sut = service;

        Task<bool> waiting = sut.WaitMigrationAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await service.MigrateAsync(TestContext.Current.CancellationToken);

        Assert.True(await waiting);
    }

    /// <summary>
    /// Captures the messages the service logs, so a log-only fix can be asserted on.
    /// </summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages) return [.. _messages];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_messages) _messages.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task Migrate_WhenTheOwnDeadlineElapses_LogsItAsElapsed()
    {
        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 1;
            }
        };

        RecordingLogger<PartMigrationService> logger = new();

        using PartMigrationService service = Create(
            repository,
            runTimeout: TimeSpan.FromMilliseconds(200),
            logger: logger);

        // The manual overload runs on a *linked* token, so the exception Npgsql raises carries that
        // linked token rather than the deadline's - comparing tokens reported the elapsed deadline
        // as "not the deadline", hiding the real cause in the log.
        Assert.Equal(PartitionMigrationStatus.TimedOut, (await service.MigrateAsync([DateTimeOffset.UnixEpoch], TestContext.Current.CancellationToken)).Status);

        Assert.Contains(logger.Messages, m => m.Contains("DeadlineElapsed: True", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Migrate_WhenTheCallerCancels_PropagatesTheCallerToken()
    {
        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return 1;
            }
        };

        RecordingLogger<PartMigrationService> logger = new();
        using PartMigrationService service = Create(repository, logger: logger);
        using CancellationTokenSource callerCts = new(TimeSpan.FromMilliseconds(200));

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.MigrateAsync([DateTimeOffset.UnixEpoch], callerCts.Token));
        Assert.Equal(callerCts.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Migrate_FinishesNormally_WhenTheServiceIsDisposedWhileTheRunIsInFlight()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await gate.Task.WaitAsync(ct);
                return 1;
            }
        };

        PartMigrationService service = Create(repository);

        Task<PartitionMigrationResult> run = service.MigrateAsync([DateTimeOffset.UnixEpoch], TestContext.Current.CancellationToken);
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // The host disposes the service on its way out while a run still holds the lock - the normal
        // end of a migration started just before shutdown.
        service.Dispose();

        gate.SetResult();

        // Signalling the completion and releasing the lock must not turn a run that actually finished
        // into a reported failure.
        Assert.Equal(1, (await run).ExecutedBatches);
    }

    [Fact]
    public async Task Migrate_QueuedCaller_FinishesNormally_WhenTheServiceIsDisposedWhileItWaits()
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeRepository repository = new()
        {
            OnMigrate = async ct =>
            {
                await gate.Task.WaitAsync(ct);
                return 1;
            }
        };

        PartMigrationService service = Create(repository);

        Task<PartitionMigrationResult> first = service.MigrateAsync([DateTimeOffset.UnixEpoch], TestContext.Current.CancellationToken);
        await repository.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // A second explicit call queues on the migration lock (WaitAsync registers the waiter before
        // returning, so it is queued by the time Dispose runs below).
        Task<PartitionMigrationResult> second = service.MigrateAsync([DateTimeOffset.UnixEpoch], TestContext.Current.CancellationToken);

        // Disposing the semaphore used to fail this queued caller with ObjectDisposedException.
        service.Dispose();

        gate.SetResult();

        Assert.Equal(1, (await first).ExecutedBatches);
        Assert.Equal(1, (await second).ExecutedBatches);
    }

    [Fact]
    public async Task WaitMigration_AfterDispose_ReturnsFalse_InsteadOfThrowing()
    {
        FakeRepository repository = new();
        PartMigrationService service = Create(repository);
        IPartitionMigrationService sut = service;

        service.Dispose();

        // The host disposes the service on its way out. A waiter that is still around must get a
        // negative answer; the one-shot signal used to hand out a token of a *disposed* source, which
        // threw ObjectDisposedException as soon as WaitMigrationAsync registered on it.
        bool completed = await sut.WaitMigrationAsync(
            TimeSpan.Zero,
            TestContext.Current.CancellationToken);

        Assert.False(completed);
    }
}
