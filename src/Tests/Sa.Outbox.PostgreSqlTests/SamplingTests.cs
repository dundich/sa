using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Telemetry;
using Sa.Partitional.PostgreSql;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.PostgreSqlTests;

public sealed class SamplingTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SingleLeaderPerDatasetAndHandover()
    {
        await using var a = new ProbeLease(fixture.DataSource, "one");
        await using var b = new ProbeLease(fixture.DataSource, "one");
        await using var other = new ProbeLease(fixture.DataSource, "two");
        Assert.True(await a.AcquireAsync(100, Ct));
        Assert.False(await b.AcquireAsync(100, Ct));
        Assert.True(await other.AcquireAsync(100, Ct));
        Assert.True(await a.AcquireAsync(105, Ct));
        Assert.False(await b.AcquireAsync(105, Ct));
        await a.DisposeAsync();
        Assert.True(await b.AcquireAsync(110, Ct));
    }

    [Theory]
    [InlineData(MetricsProfile.Minimal, false, false)]
    [InlineData(MetricsProfile.Production, true, false)]
    [InlineData(MetricsProfile.Diagnostics, true, true)]
    public void Presets(MetricsProfile profile, bool samples, bool detailed)
    {
        var metrics = new PgOutboxMetrics();
        Assert.Equal(TimeSpan.FromMinutes(1), metrics.Backlog.RefreshInterval);
        metrics.Apply(profile);
        Assert.Equal(TimeSpan.FromSeconds(detailed ? 30 : 60), metrics.Backlog.RefreshInterval);
        Assert.Equal(TimeSpan.FromMinutes(samples ? 5 : 1), metrics.Cursors.RefreshInterval);
        Assert.Equal(samples, metrics.Backlog.Enabled);
        Assert.Equal(samples, metrics.Partitions.Enabled);
        Assert.Equal(samples, metrics.Cursors.IncludeTaskCount);
        Assert.Equal(detailed, metrics.Cursors.IncludeMessageCount);
        Assert.Equal(detailed, metrics.IncludeTenantId);
        metrics.Cursors.IncludeTenantId = !detailed;
        Assert.Equal(detailed, metrics.Tags.TenantId);
        metrics.Backlog.RefreshInterval = TimeSpan.Zero;
        Assert.Throws<InvalidOperationException>(metrics.Validate);
    }

    [Fact]
    public async Task NoListenerOrDisabledNeverResolvesDatabase()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var meter = new Meter("SamplingTests");
        var settings = new PgOutboxSettings();
        settings.Metrics.CollectionMode = MetricsCollectionMode.SingleInstance;
        var sampler = new PgSampler(services, "one", settings, TimeProvider.System);
        sampler.Bind(meter);
        long errors = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == meter) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, n, _, _) => errors += n);
        listener.Start();
        await sampler.RefreshAsync(_ => false, [], Ct);
        settings.Metrics.CollectionMode = MetricsCollectionMode.Disabled;
        await sampler.RefreshAsync(_ => true, [], Ct);
        Assert.Equal(0, errors);
        settings.Metrics.CollectionMode = MetricsCollectionMode.PerInstance;
        await sampler.RefreshAsync(name => name == "cursor.idle.duration", [], Ct);
        Assert.Equal(1, errors);
        Assert.Empty(sampler.Current);
    }

    [Fact]
    public async Task EmptyTaskQueryPublishesFreshnessButCachedFailuresDoNot()
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch.AddDays(20000));
        await using var services = TestOutboxHost.Build(fixture.ConnectionString, "empty_sample", clock);
        var settings = services.GetRequiredService<PgOutboxSettings>();
        settings.Metrics.CollectionMode = MetricsCollectionMode.PerInstance;
        settings.Metrics.Cursors.IncludeTaskCount = true;
        var sampler = new PgSampler(services, OutboxScope.DefaultKey, settings, clock);
        OutboxBacklogTarget[] targets = [new("g1", TimeSpan.FromDays(7), TimeSpan.Zero)];
        Task Refresh() => sampler.RefreshAsync(name => name == "task.active", targets, Ct);

        // A missing table is a failure. Creating an empty leaf must not change its cached result.
        await Refresh();
        Assert.Empty(sampler.Current);
        var manager = services.GetRequiredKeyedService<IPartitionManager>(OutboxScope.DefaultKey);
        await manager.EnsureRangeAsync(settings.TableSettings.TaskQueue.TableName, clock.Now, [1, "g1"], Ct);
        await Refresh();
        Assert.Empty(sampler.Current);

        clock.Now += settings.Metrics.Cursors.RefreshInterval;
        await Refresh();
        var last = new OutboxMetricSeries("probe.last_success", OutboxScope.DefaultKey, State: "tasks");
        var age = new OutboxMetricSeries("probe.sample.age", OutboxScope.DefaultKey, State: "tasks");
        Assert.Equal(clock.Now.ToUnixTimeSeconds(), sampler.Current[last]);
        Assert.Equal(0, sampler.Current[age]);
        clock.Now = clock.Now.AddSeconds(1);
        await Refresh();
        Assert.Equal(1, sampler.Current[age]);
    }

    [Fact]
    public void ErrorTagsRespectPolicyAndDoNotContainMessages()
    {
        using var meter = new Meter("PolicyTests");
        var instruments = new OutboxInstruments(meter, OutboxMetricPolicy.Default with { Provider = false }, "one");
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter == meter) l.EnableMeasurementEvents(instrument);
        };
        List<KeyValuePair<string, object?>> observed = [];
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => observed.AddRange(tags.ToArray()));
        listener.Start();
        instruments.Failure(new InvalidOperationException("private"), false);
        var tag = Assert.Single(observed);
        Assert.Equal("error.type", tag.Key);
        Assert.Equal("InvalidOperationException", tag.Value);
    }

    private sealed class CountingLease : IProbeLease
    {
        public int Checks { get; private set; }

        public Task<bool> AcquireAsync(long now, CancellationToken ct)
        {
            Checks++;
            return Task.FromResult(true);
        }

        public ValueTask DisposeAsync() => default;
    }

    [Fact]
    public async Task SingleInstance_RechecksLeadershipOnlyAfterStorageReads()
    {
        using var services = new ServiceCollection().AddKeyedSingleton<IOutboxBacklogProbe>("one", new Backlog())
            .BuildServiceProvider();
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var settings = new PgOutboxSettings();
        settings.Metrics.CollectionMode = MetricsCollectionMode.SingleInstance;
        var lease = new CountingLease();
        var sampler = new PgSampler(services, "one", settings, clock, lease);
        Task Refresh() => sampler.RefreshAsync(name => name == "backlog.messages", [], Ct);

        await Refresh();
        Assert.Equal(2, lease.Checks);
        clock.Now = clock.Now.AddSeconds(1);
        await Refresh();
        Assert.Equal(3, lease.Checks);
        Assert.Equal(1, sampler.Current[new("probe.sample.age", "one", State: "backlog")]);
        clock.Now += settings.Metrics.Backlog.RefreshInterval;
        await Refresh();
        Assert.Equal(5, lease.Checks);
        await sampler.ReleaseAsync();
    }

    private sealed class Backlog : IOutboxBacklogProbe
    {
        public ValueTask<IReadOnlyList<OutboxBacklogEntry>> GetBacklogAsync(
            IReadOnlyCollection<OutboxBacklogTarget> targets, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<OutboxBacklogEntry>>([new("billing", 7, TimeSpan.Zero)]);
    }

    [Fact]
    public async Task BrokenDurationListenerDoesNotDiscardSuccessfulSample()
    {
        using var services = new ServiceCollection().AddKeyedSingleton<IOutboxBacklogProbe>("one", new Backlog())
            .BuildServiceProvider();
        using var meter = new Meter(nameof(BrokenDurationListenerDoesNotDiscardSuccessfulSample));
        var sampler = new PgSampler(services, "one", new PgOutboxSettings(), TimeProvider.System);
        sampler.Bind(meter);
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter == meter) current.EnableMeasurementEvents(instrument);
        };
        bool recorded = false;
        listener.SetMeasurementEventCallback<double>((_, _, _, _) =>
        {
            recorded = true;
            throw new IOException("listener");
        });
        listener.Start();
        await sampler.RefreshAsync(name => name == "backlog.messages", [], Ct);
        Assert.True(recorded);
        Assert.Equal(7, sampler.Current[new("backlog.messages", "one", "billing")]);
    }
}
