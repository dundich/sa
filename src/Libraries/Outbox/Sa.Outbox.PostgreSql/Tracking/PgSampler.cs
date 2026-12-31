using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.Telemetry;
using Sa.Partitional.PostgreSql;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Outbox.PostgreSql.Tracking;

internal sealed partial class PgSampler(IServiceProvider services, string key, PgOutboxSettings settings, TimeProvider clock, IProbeLease? lease = null)
    : IOutboxSampler
{
    // Npgsql executes the SET and SELECT in one implicit batch transaction. Never change session defaults.
    internal const string ReadPrefix = "SET LOCAL lock_timeout = '1ms'; ";

    private readonly PgOutboxMetrics _options = settings.Metrics;
    private IProbeLease? _lease = lease;
    private Dictionary<OutboxMetricSeries, long> _current = [];
    private readonly Dictionary<string, Sample> _samples = [];
    private Histogram<double>? _duration;
    private Counter<long>? _errors;
    private sealed record Sample(DateTimeOffset Timestamp, Dictionary<OutboxMetricSeries, long>? Values);
    private string? Provider => _options.Tags.Provider ? key : null;
    private IPgDataSource Source => PgDataSourceResolver.Resolve(services, key);
    public IReadOnlyDictionary<OutboxMetricSeries, long> Current => Volatile.Read(ref _current);

    public void Bind(Meter meter)
    {
        _duration = meter.CreateHistogram<double>("outbox.probe.duration", "s");
        _errors = meter.CreateCounter<long>("outbox.probe.errors");
    }

    public async ValueTask ReleaseAsync()
    {
        _samples.Clear();
        Volatile.Write(ref _current, []);
        if (_lease != null) await _lease.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<bool> LeaderAsync(CancellationToken ct)
    {
        if (_options.CollectionMode != MetricsCollectionMode.SingleInstance) return true;
        _lease ??= new ProbeLease(Source, key + ":" + settings.TableSettings.GetQualifiedMsgTableName());
        return await _lease.AcquireAsync(clock.GetUtcNow().ToUnixTimeSeconds(), ct).ConfigureAwait(false);
    }

    public async Task RefreshAsync(Func<string, bool> observed, IReadOnlyCollection<OutboxBacklogTarget> groups, CancellationToken ct)
    {
        var requests = Requests(observed, groups);
        if (_options.CollectionMode == MetricsCollectionMode.Disabled || requests.Count == 0)
        {
            await ReleaseAsync().ConfigureAwait(false);
            return;
        }
        try
        {
            if (!await LeaderAsync(ct).ConfigureAwait(false)) return;
            Dictionary<OutboxMetricSeries, long> values = [];
            bool refreshed = false;
            foreach (var request in requests)
                refreshed |= await CollectAsync(request, values, ct).ConfigureAwait(false);
            // Only a storage read creates a gap that warrants a second session check.
            if (!refreshed || await LeaderAsync(ct).ConfigureAwait(false)) Volatile.Write(ref _current, values);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await ReleaseAsync().ConfigureAwait(false);
            Failure("leader", ex);
        }
    }

    private sealed record Request(string Name, TimeSpan Interval, Func<CancellationToken, Task<Dictionary<OutboxMetricSeries, long>>> Read);

    private List<Request> Requests(Func<string, bool> observed, IReadOnlyCollection<OutboxBacklogTarget> groups)
    {
        List<Request> result = [];
        if (_options.Backlog.Enabled && (observed("backlog.messages") || observed("delivery.age")))
            result.Add(new("backlog", _options.Backlog.RefreshInterval, ct => BacklogAsync(groups, ct)));
        var c = _options.Cursors;
        if (c.Enabled) AddCursorRequests(result, observed, groups);
        if (_options.Partitions.Enabled && PartitionNames.Any(observed))
            result.Add(new("partitions", _options.Partitions.RefreshInterval, PartitionsAsync));
        return result;
    }

    private TagList Tags(string operation)
    {
        TagList tags = default;
        if (Provider != null) tags.Add(OutboxMetricSeries.ProviderTag, Provider);
        if (_options.Tags.Operation) tags.Add("operation", operation);
        return tags;
    }

    private void Failure(string name, Exception error)
    {
        var tags = Tags(name);
        tags.Add("error.type", error.GetType().Name);
        try { _errors?.Add(1, tags); }
        catch (Exception) { /* Listener isolation. */ }
    }

    private async Task<bool> CollectAsync(Request request, Dictionary<OutboxMetricSeries, long> values, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        bool refresh = !_samples.TryGetValue(request.Name, out var sample) || now - sample.Timestamp >= request.Interval;
        if (refresh)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                var data = await request.Read(ct).ConfigureAwait(false);
                sample = new(clock.GetUtcNow(), data);
                _samples[request.Name] = sample;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Failure(request.Name, ex);
                _samples[request.Name] = new(now, null); // Throttle failures separately from successful empty queries.
                return true;
            }
            finally
            {
                try { _duration?.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, Tags(request.Name)); }
                catch (Exception) { /* A listener failure must not invalidate the sample or lease. */ }
            }
        }
        if (sample?.Values is null) return refresh;
        foreach (var pair in sample.Values) values[pair.Key] = pair.Value;
        values[new("probe.last_success", Provider, State: request.Name)] = sample.Timestamp.ToUnixTimeSeconds();
        values[new("probe.sample.age", Provider, State: request.Name)] = (long)Math.Max(0, (now - sample.Timestamp).TotalSeconds);
        return refresh;
    }

    private static readonly string[] PartitionNames = ["partitions.count", "partitions.bytes", "partitions.index.bytes",
        "partitions.index.count", "partitions.largest.bytes", "partitions.oldest.age", "partitions.blocked", "partitions.eligible.bytes", "partitions.coverage"];

    private async Task<Dictionary<OutboxMetricSeries, long>> PartitionsAsync(CancellationToken ct)
    {
        var manager = services.GetRequiredKeyedService<IPartitionManager>(key);
        var stats = await manager.GetStatisticsAsync(ct).ConfigureAwait(false);
        Dictionary<OutboxMetricSeries, long> values = new()
        {
            [new("partitions.count", Provider)] = stats.PartitionCount,
            [new("partitions.bytes", Provider)] = stats.DataBytes + stats.IndexBytes,
            [new("partitions.index.bytes", Provider)] = stats.IndexBytes,
            [new("partitions.index.count", Provider)] = stats.IndexCount,
            [new("partitions.largest.bytes", Provider)] = stats.LargestPartitionBytes,
            [new("partitions.blocked", Provider)] = stats.Blocked,
            [new("partitions.eligible.bytes", Provider)] = stats.EligibleBytes
        };
        if (stats.Coverage is { } coverage) values[new("partitions.coverage", Provider)] = (long)coverage.TotalSeconds;
        if (stats.Oldest is { } first)
            values[new("partitions.oldest.age", Provider)] = (long)Math.Max(0, (clock.GetUtcNow() - first).TotalSeconds);
        return values;
    }
}
