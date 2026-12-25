using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.Outbox.Redis.Configuration;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Globalization;

namespace Sa.Outbox.Redis.Services;

/// <summary>
/// Trims the message streams the provider writes, by a safe floor and age.
/// </summary>
/// <remarks>
/// <para>
/// A message stream is also its consumer groups' history, so it is never trimmed by raw length: an
/// entry may be pending (rented but unacknowledged) or not yet reached by a slow group. The safe
/// floor is the smallest id any group still needs:
/// </para>
/// <list type="bullet">
/// <item>for a group with pending entries — its oldest pending id;</item>
/// <item>otherwise — its <c>last-delivered-id</c>, i.e. everything before it was delivered and
/// acknowledged;</item>
/// <item>a group that has not consumed anything yet (<c>last-delivered-id = 0-0</c>) blocks trimming
/// entirely, because it may still start at the beginning.</item>
/// </list>
/// <para>
/// The entry finally removed is below <c>min(safeFloor, now - StreamMaxAge)</c>: older than the
/// retention window <b>and</b> needed by no group. A stream with no group is not trimmed either — a
/// group created later with <c>StartFrom = Beginning</c> would otherwise start on a hole.
/// </para>
/// <para>
/// Trimming runs inline after a publish batch, throttled per stream by
/// <see cref="RedisOutboxRetentionSettings.TrimInterval"/> so a busy stream does not pay the
/// <c>XINFO</c>/<c>XPENDING</c> round trips on every batch.
/// </para>
/// </remarks>
internal sealed partial class RedisOutboxTrimmer(
    IDatabase database,
    RedisOutboxSettings settings,
    TimeProvider timeProvider,
    ILogger<RedisOutboxTrimmer>? logger = null)
{
    /// <summary>Above this many tracked streams, expired throttle entries are pruned.</summary>
    private const int ThrottlePruneThreshold = 4096;

    private readonly ILogger _logger = logger ?? NullLogger<RedisOutboxTrimmer>.Instance;

    /// <summary>Next allowed trim instant per Redis key, UTC ticks.</summary>
    private readonly ConcurrentDictionary<string, long> _nextTrimAtUtcTicks = new(StringComparer.Ordinal);

    /// <summary>
    /// Trims the message stream if retention is enabled and the throttle allows it. Called after a
    /// publish batch appended to <paramref name="streamKey"/>.
    /// </summary>
    public async ValueTask TrimAfterPublishAsync(
        RedisKey streamKey,
        CancellationToken cancellationToken)
    {
        RedisOutboxRetentionSettings retention = settings.RetentionSettings;

        if (!retention.Enabled || cancellationToken.IsCancellationRequested)
            return;

        // XADD and tenant registration have both succeeded. Cancellation can skip
        // this maintenance but must never signal that the caller should republish.
        try
        {
            DateTimeOffset now = timeProvider.GetUtcNow();
            if (TryBeginTrim(streamKey.ToString(), now))
                await TrimStreamAsync(streamKey, retention, now, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the optional trim was cancelled.
        }
        catch (Exception ex)
        {
            LogRetentionFailed(_logger, streamKey.ToString(), ex);
        }
    }

    // Group creation, delivery and acknowledgement cannot interleave with the floor calculation.
    // Compare canonical decimal components as strings: Lua doubles cannot represent every Redis id.
    private const string TrimScript = """
        local function less(a, b)
            if #a ~= #b then return #a < #b end
            return a < b
        end
        local function earlier(a, b)
            if not b then return true end
            local am, asq = string.match(a, '^(%d+)%-(%d+)$')
            local bm, bsq = string.match(b, '^(%d+)%-(%d+)$')
            if am == bm then return less(asq, bsq) end
            return less(am, bm)
        end
        local groups = redis.call('XINFO', 'GROUPS', KEYS[1])
        if #groups == 0 then return {0, ''} end
        local floor = ARGV[1] ~= '' and ARGV[1] or nil
        for _, fields in ipairs(groups) do
            local group = {}
            for i = 1, #fields, 2 do group[fields[i]] = fields[i+1] end
            local id = group['last-delivered-id']
            if not id or id == '0-0' then return {0, ''} end
            if group.pending > 0 then
                local rows = redis.call('XPENDING', KEYS[1], group.name, '-', '+', 1)
                if #rows == 0 then return {0, ''} end
                if earlier(rows[1][1], id) then id = rows[1][1] end
            end
            if earlier(id, floor) then floor = id end
        end
        local args = {'MINID', ARGV[2], floor}
        if ARGV[2] == '~' and ARGV[3] ~= '0' then
            args[4], args[5] = 'LIMIT', ARGV[3]
        end
        return {redis.call('XTRIM', KEYS[1], unpack(args)), floor}
        """;

    private async ValueTask TrimStreamAsync(
        RedisKey streamKey,
        RedisOutboxRetentionSettings retention,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string cutoff = retention.StreamMaxAge > TimeSpan.Zero
            ? string.Create(CultureInfo.InvariantCulture, $"{AgeCutoffMilliseconds(now, retention.StreamMaxAge)}-0")
            : string.Empty;
        if (cancellationToken.IsCancellationRequested) return;
        var response = await database.ScriptEvaluateAsync(TrimScript, [streamKey],
            [cutoff, retention.Approximate ? "~" : "=", retention.TrimLimit]).ConfigureAwait(false);
        var result = (RedisResult[]?)response ?? throw new InvalidDataException("Missing Redis trim result.");
        long removed = (long)result[0];
        if (removed > 0)
            LogStreamTrimmed(_logger, streamKey, (string?)result[1], removed);
    }

    /// <summary>
    /// Returns <see langword="true"/> once per <see cref="RedisOutboxRetentionSettings.TrimInterval"/>
    /// for a key, and <see langword="false"/> while the key is still throttled.
    /// </summary>
    private bool TryBeginTrim(string key, DateTimeOffset now)
    {
        long nowTicks = now.UtcTicks;
        long nextTicks = now.Add(settings.RetentionSettings.TrimInterval).UtcTicks;

        while (true)
        {
            if (!_nextTrimAtUtcTicks.TryGetValue(key, out long dueTicks))
            {
                if (_nextTrimAtUtcTicks.TryAdd(key, nextTicks))
                {
                    PruneThrottleIfNeeded(nowTicks);
                    return true;
                }

                continue;
            }

            if (nowTicks < dueTicks)
                return false;

            if (_nextTrimAtUtcTicks.TryUpdate(key, nextTicks, dueTicks))
                return true;
        }
    }

    private void PruneThrottleIfNeeded(long nowTicks)
    {
        if (_nextTrimAtUtcTicks.Count <= ThrottlePruneThreshold)
            return;

        foreach (KeyValuePair<string, long> entry in _nextTrimAtUtcTicks)
        {
            if (entry.Value <= nowTicks)
            {
                _nextTrimAtUtcTicks.TryRemove(entry);
            }
        }
    }

    private static ulong AgeCutoffMilliseconds(DateTimeOffset now, TimeSpan maxAge)
    {
        long nowMilliseconds = now.ToUnixTimeMilliseconds();
        long ageMilliseconds = (long)maxAge.TotalMilliseconds;

        return ageMilliseconds >= nowMilliseconds ? 0 : (ulong)(nowMilliseconds - ageMilliseconds);
    }

    [LoggerMessage(
        EventId = 8101,
        Level = LogLevel.Debug,
        Message = "Trimmed message stream '{Stream}' up to '{TrimBefore}': {Removed} entries removed.")]
    static partial void LogStreamTrimmed(ILogger logger, RedisKey stream, RedisValue trimBefore, long removed);

    [LoggerMessage(
        EventId = 8103,
        Level = LogLevel.Warning,
        Message = "Retention trim of '{Stream}' failed; publishing and delivery are unaffected and the next attempt is due after TrimInterval.")]
    static partial void LogRetentionFailed(ILogger logger, string stream, Exception exception);
}
