using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Telemetry;

namespace Sa.Outbox.Tests;

public sealed class PublicContractTests
{
    [Fact]
    public async Task ProviderMetrics_AreOptionalAndRespectSharedSettings()
    {
        var services = new ServiceCollection();
        await using var empty = services.BuildServiceProvider();
        Assert.Null(OutboxProviderMetrics.Resolve(empty, "test"));
        services.AddOutboxTelemetry().AddSaOutboxProviderTelemetry(_ => new() { MeterName = "test.first" });
        await using var provider = services.BuildServiceProvider();
        var metrics = OutboxProviderMetrics.Resolve(provider, "test");
        Assert.NotNull(metrics);
        using (metrics.Database("read")) metrics.Empty();
        Assert.Throws<ArgumentOutOfRangeException>(() => metrics.RecordDead("group", -1));
        Assert.Empty(OutboxProviderContext.GetRoutes(provider, "test"));

        services.AddSaOutboxProviderTelemetry(_ => new() { MeterName = "test.second" });
        await using var conflicting = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => OutboxProviderMetrics.Resolve(conflicting, "test"));
    }
}
