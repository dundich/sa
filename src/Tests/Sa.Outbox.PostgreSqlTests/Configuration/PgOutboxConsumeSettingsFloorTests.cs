using Sa.Outbox.PostgreSql.Configuration;

namespace Sa.Outbox.PostgreSqlTests.Configuration;

/// <summary>
/// The resolved floor is derived from <c>msg_seq</c> rows filtered by <c>tenant_id</c>, so it is
/// per (consumer group, tenant, part). A group-only key handed the first tenant's boundary to the rest.
/// </summary>
public class PgOutboxConsumeSettingsFloorTests
{
    [Fact]
    public void ReadAndUpdate_KeepHotFloorsInCache()
    {
        var settings = new PgOutboxConsumeSettings();
        int limit = PgOutboxConsumeSettings.MaxResolvedFloors;
        for (int i = 0; i < limit; i++)
            settings.SetResolvedFloor("grp", i, "orders", i);

        Assert.True(settings.TryGetResolvedFloor("grp", 0, "orders", out _));
        settings.SetResolvedFloor("grp", 1, "orders", 42);
        settings.SetResolvedFloor("other", 0, "audit", 10);
        settings.SetResolvedFloor("other", 1, "audit", 11);

        Assert.False(settings.TryGetResolvedFloor("grp", 2, "orders", out _));
        Assert.False(settings.TryGetResolvedFloor("grp", 3, "orders", out _));
        Assert.True(settings.TryGetResolvedFloor("grp", 0, "orders", out _));
        Assert.True(settings.TryGetResolvedFloor("grp", 1, "orders", out long updated));
        Assert.Equal(42, updated);
        settings.WithMinOffset("grp", DateTimeOffset.UnixEpoch);
        Assert.False(settings.TryGetResolvedFloor("grp", 0, "orders", out _));
        Assert.True(settings.TryGetResolvedFloor("other", 0, "audit", out _));
    }

    [Fact]
    public void ResolvedFloor_IsScopedByTenant()
    {
        var settings = new PgOutboxConsumeSettings();

        settings.SetResolvedFloor("grp", tenantId: 1, part: "orders", floor: 100);
        settings.SetResolvedFloor("grp", tenantId: 2, part: "orders", floor: 200);

        Assert.True(settings.TryGetResolvedFloor("grp", 1, "orders", out long first));
        Assert.Equal(100, first);
        Assert.False(settings.TryGetResolvedFloor("grp", 1, "other", out _));

        Assert.True(settings.TryGetResolvedFloor("grp", 2, "orders", out long second));
        Assert.Equal(200, second);

        Assert.False(settings.TryGetResolvedFloor("grp", 3, "orders", out _));
        Assert.False(settings.TryGetResolvedFloor("other", 1, "orders", out _));
    }

    [Fact]
    public void ResolvedFloorCache_IsBounded_AndRetainedForConfiguredGroup()
    {
        var settings = new PgOutboxConsumeSettings();

        for (int tenant = 0; tenant < PgOutboxConsumeSettings.MaxResolvedFloors + 57; tenant++)
            settings.SetResolvedFloor("grp", tenant, "orders", tenant);

        Assert.False(settings.TryGetResolvedFloor("grp", 0, "orders", out _));
        Assert.True(settings.TryGetResolvedFloor("grp", PgOutboxConsumeSettings.MaxResolvedFloors + 56, "orders", out long newest));
        Assert.Equal(PgOutboxConsumeSettings.MaxResolvedFloors + 56, newest);

        settings.WithMinOffset("grp", DateTimeOffset.UtcNow);
        Assert.False(settings.TryGetResolvedFloor("grp", PgOutboxConsumeSettings.MaxResolvedFloors + 56, "orders", out _));
    }
}
