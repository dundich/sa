using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Sa.Partitional.PostgreSql;

/// <summary>Maintenance events emitted without a storage probe.</summary>
public static class PartitionTelemetry
{
    /// <summary>Subscribe using AddMeter or WithPartitions.</summary>
    public const string MeterName = "Sa.Partitional.PostgreSql";

    private static readonly Meter Meter = new(MeterName);
    private static readonly Counter<long> Runs = Meter.CreateCounter<long>("partition.runs");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("partition.duration", "s");
    private static readonly Counter<long> Errors = Meter.CreateCounter<long>("partition.errors");
    private static readonly Gauge<long> Success = Meter.CreateGauge<long>("partition.last_success", "s");
    private static readonly Counter<long> Dropped = Meter.CreateCounter<long>("partition.dropped");
    private static readonly Counter<long> Archived = Meter.CreateCounter<long>("partition.archived");
    private static readonly Counter<long> Freed = Meter.CreateCounter<long>("partition.freed.bytes", "By");
    private static readonly Counter<long> Skipped = Meter.CreateCounter<long>("partition.skipped");
    private static readonly Counter<long> Limited = Meter.CreateCounter<long>("partition.limit_reached");
    private static readonly Counter<long> Migrated = Meter.CreateCounter<long>("partition.migration.batches");
    private static readonly Histogram<double> Wait = Meter.CreateHistogram<double>("partition.cleanup.lock.wait", "ms");
    private static readonly Histogram<double> Held = Meter.CreateHistogram<double>("partition.cleanup.lock.held", "ms");

    private static readonly Histogram<double> Verify = Meter.CreateHistogram<double>("partition.cleanup.lock.identity", "ms");
    private static readonly Histogram<double> Guard = Meter.CreateHistogram<double>("partition.cleanup.lock.guard", "ms");
    private static readonly Histogram<double> Ddl = Meter.CreateHistogram<double>("partition.cleanup.lock.ddl", "ms");
    private static readonly Histogram<double> Commit = Meter.CreateHistogram<double>("partition.cleanup.lock.commit", "ms");

    private static readonly Histogram<double> Evidence = Meter.CreateHistogram<double>("partition.cleanup.lock.evidence", "ms");

    internal static void RecordLock(string module, long evidence, long started, long acquired, long verified, long guarded, long executed)
    {
        try
        {
            var tag = new KeyValuePair<string, object?>("module", module);
            var committed = Stopwatch.GetTimestamp();
            var held = Stopwatch.GetElapsedTime(acquired, committed);
            Evidence.Record(Stopwatch.GetElapsedTime(evidence, started).TotalMilliseconds, tag);
            Wait.Record(Stopwatch.GetElapsedTime(started, acquired).TotalMilliseconds, tag);
            Held.Record(held.TotalMilliseconds, tag);
            Verify.Record(Stopwatch.GetElapsedTime(acquired, verified).TotalMilliseconds, tag);
            Guard.Record(Stopwatch.GetElapsedTime(verified, guarded).TotalMilliseconds, tag);
            Ddl.Record(Stopwatch.GetElapsedTime(guarded, executed).TotalMilliseconds, tag);
            Commit.Record(Stopwatch.GetElapsedTime(executed, committed).TotalMilliseconds, tag);
        }
        catch (Exception) { /* Observers cannot change a committed DDL. */ }
    }

    private static readonly Counter<long> Created = Meter.CreateCounter<long>("partition.created");
    private static readonly Gauge<long> Coverage = Meter.CreateGauge<long>("partition.coverage", "s");
    internal static bool TrackCreation => Created.Enabled;
    internal static void RecordCreation(string module)
    {
        try { Created.Add(1, new KeyValuePair<string, object?>("module", module)); }
        catch (Exception) { /* Observers cannot change a committed migration. */ }
    }

    private static readonly Gauge<long> Count = Meter.CreateGauge<long>("partition.count");
    private static readonly Gauge<long> Size = Meter.CreateGauge<long>("partition.bytes", "By");
    private static readonly Gauge<long> IndexSize = Meter.CreateGauge<long>("partition.index.bytes", "By");
    private static readonly Gauge<long> Largest = Meter.CreateGauge<long>("partition.largest.bytes", "By");
    private static readonly Gauge<long> Age = Meter.CreateGauge<long>("partition.oldest.age", "s");
    private static readonly Gauge<long> Eligible = Meter.CreateGauge<long>("partition.eligible.bytes", "By");
    private static readonly Gauge<long> Blocked = Meter.CreateGauge<long>("partition.blocked");

    internal static void Record(string module, PartitionCleanupResult result, bool success, DateTimeOffset now)
    {
        try
        {
            var tags = Run(module, "cleanup", result.Duration, success, now);
            Dropped.Add(result.Dropped, tags);
            Archived.Add(result.Archived, tags);
            Freed.Add(result.FreedBytes, tags);
            if (result.LimitReached) Limited.Add(1, tags);
            tags.Add("reason", "blocked");
            Skipped.Add(result.Blocked, tags);
            tags[tags.Count - 1] = new("reason", result.LimitReached ? "limit" : "other");
            Skipped.Add(result.Skipped, tags);
        }
        catch (Exception) { /* Observers cannot change a committed result. */ }
    }

    internal static void Migration(string module, long start, int? batches, DateTimeOffset now)
    {
        try
        {
            var tags = Run(module, "migration", Stopwatch.GetElapsedTime(start), batches.HasValue, now);
            if (batches.HasValue) Migrated.Add(batches.Value, tags);
        }
        catch (Exception) { /* Observers cannot change a migration. */ }
    }

    private static TagList Run(string module, string operation, TimeSpan elapsed, bool success, DateTimeOffset now)
    {
        TagList tags = new() { { "module", module }, { "operation", operation } };
        Runs.Add(1, tags);
        Duration.Record(elapsed.TotalSeconds, tags);
        if (success) Success.Record(now.ToUnixTimeSeconds(), tags);
        else Errors.Add(1, tags);
        return tags;
    }

    internal static void Inventory(string module, PartitionStatistics stats, DateTimeOffset now)
    {
        try
        {
            TagList tags = new() { { "module", module } };
            Count.Record(stats.PartitionCount, tags);
            if (stats.Coverage is { } coverage) Coverage.Record((long)coverage.TotalSeconds, tags);
            Size.Record(stats.DataBytes + stats.IndexBytes, tags);
            IndexSize.Record(stats.IndexBytes, tags);
            Largest.Record(stats.LargestPartitionBytes, tags);
            Eligible.Record(stats.EligibleBytes, tags);
            Blocked.Record(stats.Blocked, tags);
            if (stats.Oldest is { } first) Age.Record((long)Math.Max(0, (now - first).TotalSeconds), tags);
        }
        catch (Exception) { /* Observer isolation. */ }
    }
}
