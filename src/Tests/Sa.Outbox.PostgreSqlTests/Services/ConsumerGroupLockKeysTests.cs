using Sa.Outbox.PostgreSql.Services;

namespace Sa.Outbox.PostgreSqlTests.Services;

/// <summary>
/// Unit tests (no database) for the advisory-lock key cache the task loader polls through.
/// </summary>
public class ConsumerGroupLockKeysTests
{
    [Fact]
    public void Get_ReturnsTheSameKeyAsTheCalculation()
    {
        var keys = new ConsumerGroupLockKeys();
        var group = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 7);
        var sameGroup = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 7);

        Assert.Equal(OutboxTaskLoader.CalculateLockKey(group), keys.Get(group).Key);
        Assert.Same(keys.Get(group), keys.Get(sameGroup));
    }

    [Fact]
    public void Get_DistinctTenants_GetDistinctKeys()
    {
        var keys = new ConsumerGroupLockKeys();

        Assert.NotEqual(
            keys.Get(new OutboxTaskLoader.ConsumerGroupIdentifier("group", 1)).Key,
            keys.Get(new OutboxTaskLoader.ConsumerGroupIdentifier("group", 2)).Key);
    }

    [Fact]
    public void Get_StaysBounded_WhenTheTenantSetKeepsChanging()
    {
        // A dynamically discovered tenant set used to leave one entry per pair ever seen for the
        // life of the process: the cache is capped and evicts one entry at a time.
        var keys = new ConsumerGroupLockKeys(maxKeys: 4);

        for (int tenant = 0; tenant < 100; tenant++)
        {
            keys.Get(new OutboxTaskLoader.ConsumerGroupIdentifier("group", tenant));
        }

        Assert.Equal(4, keys.Count);
    }

    [Fact]
    public void Get_AfterTheCapEvictsAnEntry_StillReturnsTheRightKey()
    {
        var keys = new ConsumerGroupLockKeys(maxKeys: 2);
        var group = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 42);

        keys.Get(new OutboxTaskLoader.ConsumerGroupIdentifier("group", 1));
        keys.Get(new OutboxTaskLoader.ConsumerGroupIdentifier("group", 2));

        Assert.Equal(OutboxTaskLoader.CalculateLockKey(group), keys.Get(group).Key);
        Assert.Equal(2, keys.Count);
    }

    [Fact]
    public void Get_EvictsLeastRecentlyUsed_NotTheWholeCache()
    {
        var keys = new ConsumerGroupLockKeys(maxKeys: 2);
        var first = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 1);
        var second = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 2);
        var third = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 3);

        keys.Get(first);
        keys.Get(second);
        keys.Get(first); // first is now the most recently used
        keys.Get(third); // evicts second

        Assert.Equal(2, keys.Count);
        Assert.True(keys.Contains(first));
        Assert.False(keys.Contains(second));
        Assert.True(keys.Contains(third));
    }

    [Fact]
    public void TaskFloor_IsLazyBoundedAndIsolatedAcrossEvictionAndSequenceRestart()
    {
        var keys = new ConsumerGroupLockKeys(maxKeys: 2, timeProvider: new FixedTimeProvider(DateTimeOffset.UnixEpoch));
        var group = new OutboxTaskLoader.ConsumerGroupIdentifier("orders", 1);
        var entry = keys.Get(group);
        Assert.Equal((new TaskCursor(0), false), entry.BeginPoll(1, 200, replaying: true, offset: 10));
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(1, 200, replaying: false, offset: 9));
        entry.Advance(1, new TaskCursor(100), offset: 9);
        entry.Advance(1, new TaskCursor(50), offset: 9);
        for (int i = 0; i < 7; i++) Assert.Equal((new TaskCursor(100), false), entry.BeginPoll(1, 200, false, offset: 10));
        Assert.Equal((new TaskCursor(100), true), entry.BeginPoll(1, 200, false, offset: 10));
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(2, 200, false, offset: 10));
        entry.Advance(1, new TaskCursor(199), offset: 9);
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(2, 200, false, offset: 10));
        entry.Advance(2, new TaskCursor(100), offset: 9);
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(2, 10, false, offset: 10));
        Assert.Equal((new TaskCursor(0), false), entry.BeginPoll(0, 0, false, offset: 10));

        Assert.Equal((new TaskCursor(0), true), keys.Get(new("orders", 2)).BeginPoll(1, 200, false, offset: 10));
        Assert.Equal((new TaskCursor(0), true), keys.Get(new("other", 1)).BeginPoll(1, 200, false, offset: 10));
        entry.Advance(0, new TaskCursor(150), offset: 9);
        Assert.NotSame(entry, keys.Get(group));
        Assert.Equal((new TaskCursor(0), true), keys.Get(group).BeginPoll(1, 200, false, offset: 10));
    }

    [Fact]
    public void TaskFloor_OnlyCommittedGroupProgressTriggersTheNextLazyRefresh()
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var entry = new ConsumerGroupLockKeys(timeProvider: clock).Get(new("orders", 1));
        Assert.True(entry.BeginPoll(1, 100, false, 0).Refresh);
        entry.Advance(1, new TaskCursor(80), 0);

        // Other tenants advance the sequence, but this group has not loaded anything.
        for (int i = 1; i <= 20; i++) Assert.False(entry.BeginPoll(1, 100 + i, false, 0).Refresh);
        Assert.True(entry.BeginPoll(1, 120, false, 10).Refresh);
        // Simulate rollback by withholding Advance. The next poll must retry the probe.
        Assert.True(entry.BeginPoll(1, 120, false, 10).Refresh);
        entry.Advance(1, new TaskCursor(100), 10);
        for (int i = 0; i < 7; i++) Assert.False(entry.BeginPoll(1, 120, false, 11).Refresh);
        Assert.True(entry.BeginPoll(1, 120, false, 11).Refresh);
    }

    [Fact]
    public void TaskFloor_SafetyRefreshBypassesPollLimitButWaitsForReplayAndCommit()
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var entry = new ConsumerGroupLockKeys(timeProvider: clock).Get(new("orders", 1));
        Assert.True(entry.BeginPoll(1, 100, false, 10).Refresh);
        entry.Advance(1, new TaskCursor(100, [5]), 10);
        clock.Now += TimeSpan.FromMilliseconds(29_999);
        Assert.False(entry.BeginPoll(1, 100, false, 10).Refresh);
        clock.Now += TimeSpan.FromMilliseconds(1);
        Assert.False(entry.BeginPoll(1, 100, true, 10).Refresh);
        Assert.True(entry.BeginPoll(1, 100, false, 10).Refresh);
        Assert.True(entry.BeginPoll(1, 100, false, 10).Refresh);
        entry.Advance(1, new TaskCursor(100), 10);
        Assert.False(entry.BeginPoll(1, 101, false, 10).Refresh);
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.True(entry.BeginPoll(1, 100, false, 10).Refresh);
        Assert.True(entry.BeginPoll(1, 101, false, 10).Refresh);
    }

    [Fact]
    public void IdleProbe_RequiresThreeEmptyRentsAndRejectsAnInFlightStaleResult()
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var entry = new ConsumerGroupLockKeys(timeProvider: clock).Get(new("orders", 1));
        Assert.True(entry.BeginPoll(1, 100, false, 10).Refresh);
        entry.Advance(1, new TaskCursor(100), 10);
        for (int i = 0; i < 3; i++)
        {
            Assert.False(entry.TryGetIdleProbe(out _));
            entry.ReportRent(empty: true);
        }
        Assert.True(entry.TryGetIdleProbe(out var probe));
        entry.ReportRent(empty: false);
        Assert.False(entry.ConfirmIdle(probe));
        Assert.False(entry.TryGetIdleProbe(out _));

        for (int i = 0; i < 3; i++) entry.ReportRent(empty: true);
        Assert.True(entry.TryGetIdleProbe(out probe));
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.False(entry.ConfirmIdle(probe));
        Assert.False(entry.BeginPoll(1, 100, true, 10).Refresh);
        Assert.True(entry.BeginPoll(1, 100, false, 10).Refresh);
        Assert.False(entry.TryGetIdleProbe(out _));
        entry.Advance(1, new TaskCursor(100), 10);
        Assert.True(entry.TryGetIdleProbe(out probe));
        entry.BeginPoll(1, 101, false, 10);
        Assert.False(entry.ConfirmIdle(probe));
        Assert.False(entry.TryGetIdleProbe(out _));
        entry.BeginPoll(2, 101, false, 10);
        entry.Advance(2, new TaskCursor(101), 10);
        Assert.False(entry.TryGetIdleProbe(out _));
    }

    [Fact]
    public void Get_WithNonPositiveCap_DoesNotCache()
    {
        var keys = new ConsumerGroupLockKeys(maxKeys: 0);
        var group = new OutboxTaskLoader.ConsumerGroupIdentifier("group", 1);

        Assert.Equal(OutboxTaskLoader.CalculateLockKey(group), keys.Get(group).Key);
        Assert.Equal(0, keys.Count);
    }
}
