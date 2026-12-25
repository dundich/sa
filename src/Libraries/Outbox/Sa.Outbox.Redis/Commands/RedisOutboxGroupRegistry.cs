using Microsoft.Extensions.Logging;
using Sa.Outbox.Redis.Configuration;
using StackExchange.Redis;
using System.Collections.Concurrent;

namespace Sa.Outbox.Redis.Commands;

/// <summary>
/// Creates the Redis consumer group of a (stream, consumer group) pair on first use, at the start
/// position required by <see cref="RedisOutboxConsumeSettings.StartFrom"/>.
/// </summary>
/// <remarks>
/// A created group is remembered in-process, so the check is not a round trip on every poll. The
/// group lives in the stream and is never removed by the provider.
/// </remarks>
internal sealed partial class RedisOutboxGroupRegistry(IDatabase database, RedisOutboxSettings settings, ILogger<RedisOutboxGroupRegistry>? logger = null)
{
    private const string ConsumerPrefix = "sa:outbox:";

    internal static string ConsumerName(string transactionId) => ConsumerPrefix + transactionId;

    // Empty polls and transfers by XAUTOCLAIM can strand consumers for which no
    // finish will ever arrive. Sweep only generated transaction names. XINFO and
    // DELCONSUMER must be atomic because deleting a consumer also deletes its PEL.
    private const string Sweep = """
        local removed = 0
        for _, fields in ipairs(redis.call('XINFO', 'CONSUMERS', KEYS[1], ARGV[1])) do
            local consumer = {}
            for i = 1, #fields, 2 do consumer[fields[i]] = fields[i+1] end
            local name = consumer.name
            if consumer.pending == 0 and string.sub(name, 1, #ARGV[2]) == ARGV[2] then
                redis.call('XGROUP', 'DELCONSUMER', KEYS[1], ARGV[1], name)
                removed = removed + 1
                if removed == 512 then break end
            end
        end
        return removed
        """;

    internal const int SweepInterval = 64;

    private sealed class GroupState
    {
        private int _polls;

        public bool SweepDue() => Interlocked.Increment(ref _polls) % SweepInterval == 0;
    }

    private readonly ConcurrentDictionary<(string Stream, string Group), GroupState> _known = new();

    internal void Forget(RedisKey stream, RedisValue group)
        => _known.TryRemove((stream.ToString(), group.ToString()), out _);

    private async Task SweepAsync(RedisKey stream, RedisValue group)
    {
        try
        {
            await database.ScriptEvaluateAsync(Sweep, [stream], [group, ConsumerPrefix]).ConfigureAwait(false);
        }
        catch (RedisException ex)
        {
            if (logger is not null) LogSweepFailed(logger, stream, group, ex);
        }
    }

    [LoggerMessage(8204, LogLevel.Warning, "Could not prune idle Outbox consumers for stream {Stream}, group {Group}.")]
    private static partial void LogSweepFailed(ILogger logger, RedisKey stream, RedisValue group, Exception exception);

    public async ValueTask EnsureAsync(
        RedisKey stream,
        RedisValue group,
        DateTimeOffset lookbackFloor,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var key = (stream.ToString(), group.ToString());

        if (_known.TryGetValue(key, out var state))
        {
            if (state.SweepDue()) await SweepAsync(stream, group).ConfigureAwait(false);
            return;
        }

        try
        {
            await database
                .StreamCreateConsumerGroupAsync(stream, group, ResolveStart(lookbackFloor), createStream: true)
                .ConfigureAwait(false);
        }
        catch (RedisServerException ex) when (ex.Message.Contains("BUSYGROUP", StringComparison.Ordinal))
        {
            // Another instance won the race — the group exists, which is all we need.
        }

        _known.TryAdd(key, new GroupState());
    }

    private RedisValue ResolveStart(DateTimeOffset lookbackFloor)
    {
        return settings.ConsumeSettings.StartFrom switch
        {
            RedisOutboxGroupStart.Beginning => "0-0",
            RedisOutboxGroupStart.Now => "$",
            _ => lookbackFloor == default ? "0-0" : $"{lookbackFloor.ToUnixTimeMilliseconds()}-0",
        };
    }
}
