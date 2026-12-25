using Sa.Outbox.Delivery;

namespace Sa.Outbox.Tests;

public sealed class ConsumerTimerTests
{
    [Theory]
    [InlineData(1L)]
    [InlineData(TimeSpan.TicksPerMillisecond - 1L)]
    [InlineData(uint.MaxValue * TimeSpan.TicksPerMillisecond)]
    public void InvalidTimersAreRejectedAtBootstrapAndOnUpdate(long ticks)
    {
        var builder = new OutboxConsumerSettingsBuilder().WithConsumerGroupId("group");
        var duration = TimeSpan.FromTicks(ticks);
        Assert.Throws<ArgumentException>(() => builder.WithLockRenewal(duration));
        Assert.Throws<ArgumentException>(() => builder.WithIterationDelay(duration));
        Assert.Throws<ArgumentException>(() => builder.WithPerTenantTimeout(duration));
        var settings = builder.Build() with
        {
            LockDuration = TimeSpan.FromDays(60),
            LockRenewal = duration,
            IterationDelay = duration,
            PerTenantTimeout = duration
        };
        var errors = settings.Validate();
        Assert.Contains(errors, e => e.Contains(nameof(settings.LockRenewal), StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains(nameof(settings.IterationDelay), StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains(nameof(settings.PerTenantTimeout), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(uint.MaxValue - 1L)]
    public void ValidTimerBoundariesPreserveOptionalZero(long milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        var settings = new OutboxConsumerSettingsBuilder().WithConsumerGroupId("group")
            .WithLockDuration(TimeSpan.FromDays(60)).WithLockRenewal(duration)
            .WithIterationDelay(duration).WithPerTenantTimeout(duration).Build();
        Assert.Empty(settings.Validate());
        Assert.Empty((settings with { IterationDelay = TimeSpan.Zero, PerTenantTimeout = TimeSpan.Zero }).Validate());
        Assert.NotEmpty((settings with { LockRenewal = TimeSpan.Zero }).Validate());
    }
}
