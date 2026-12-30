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
        var keys = new ConsumerGroupLockKeys(maxKeys: 2);
        var group = new OutboxTaskLoader.ConsumerGroupIdentifier("orders", 1);
        var entry = keys.Get(group);
        Assert.Equal((new TaskCursor(0), false), entry.BeginPoll(1, 200, replaying: true));
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(1, 200, replaying: false));
        entry.Advance(1, new TaskCursor(100));
        entry.Advance(1, new TaskCursor(50));
        for (int i = 0; i < 7; i++) Assert.Equal((new TaskCursor(100), false), entry.BeginPoll(1, 200, false));
        Assert.Equal((new TaskCursor(100), true), entry.BeginPoll(1, 200, false));
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(2, 200, false));
        entry.Advance(1, new TaskCursor(199));
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(2, 200, false));
        entry.Advance(2, new TaskCursor(100));
        Assert.Equal((new TaskCursor(0), true), entry.BeginPoll(2, 10, false));
        Assert.Equal((new TaskCursor(0), false), entry.BeginPoll(0, 0, false));

        Assert.Equal((new TaskCursor(0), true), keys.Get(new("orders", 2)).BeginPoll(1, 200, false));
        Assert.Equal((new TaskCursor(0), true), keys.Get(new("other", 1)).BeginPoll(1, 200, false));
        entry.Advance(0, new TaskCursor(150));
        Assert.NotSame(entry, keys.Get(group));
        Assert.Equal((new TaskCursor(0), true), keys.Get(group).BeginPoll(1, 200, false));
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
