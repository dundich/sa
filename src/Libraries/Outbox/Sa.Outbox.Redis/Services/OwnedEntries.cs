using StackExchange.Redis;

namespace Sa.Outbox.Redis.Services;

/// <summary>Check the PEL owner and apply each page in a single Redis operation.</summary>
internal static class OwnedEntries
{
    // Do not renew a stale client-side list: XCLAIM with zero idle time would take
    // ownership back from a worker that reclaimed an entry between the two commands.
    private const string RenewPage = """
        local rows = redis.call('XPENDING', KEYS[1], ARGV[1], ARGV[3], '+', ARGV[4], ARGV[2])
        if #rows == 0 then return {0, ''} end
        local ids = {}
        for i, row in ipairs(rows) do ids[i] = row[1] end
        local cursor = #rows == tonumber(ARGV[4]) and '(' .. ids[#ids] or ''
        ids[#ids+1] = 'JUSTID'
        local renewed = redis.call('XCLAIM', KEYS[1], ARGV[1], ARGV[2], 0, unpack(ids))
        return {#renewed, cursor}
        """;

    private const string FinishPage = """
        local ack = {}
        local retained = 0
        for i = 3, #ARGV, 2 do
            local id = ARGV[i]
            local rows = redis.call('XPENDING', KEYS[1], ARGV[1], id, id, 1)
            if #rows == 1 and rows[1][2] == ARGV[2] then
                if ARGV[i+1] == '1' then ack[#ack+1] = id else retained = retained + 1 end
            end
        end
        if #ack == 0 then return retained end
        return retained + redis.call('XACK', KEYS[1], ARGV[1], unpack(ack))
        """;

    internal const int PageSize = 512;

    internal static async Task<int> RenewAsync(IDatabase database, RedisKey stream, OutboxMessageFilter filter, CancellationToken ct)
    {
        int total = 0;
        string? start = "-";
        do
        {
            ct.ThrowIfCancellationRequested();
            var response = await database.ScriptEvaluateAsync(RenewPage, [stream],
                [filter.ConsumerGroupId, filter.TransactId, start, PageSize]).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var page = (RedisResult[])response!;
            total += (int)page![0];
            start = (string?)page[1];
        } while (!string.IsNullOrEmpty(start));
        return total;
    }

    internal readonly record struct Outcome(RedisValue Id, bool Acknowledge);

    internal static async Task<int> FinishAsync(IDatabase database, RedisKey stream, OutboxMessageFilter filter,
        List<Outcome> outcomes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int total = 0;
        for (int start = 0; start < outcomes.Count; start += PageSize)
        {
            int count = Math.Min(PageSize, outcomes.Count - start);
            var args = new RedisValue[2 + count * 2];
            args[0] = filter.ConsumerGroupId;
            args[1] = filter.TransactId;
            for (int i = 0; i < count; i++)
            {
                var outcome = outcomes[start + i];
                args[2 + i * 2] = outcome.Id;
                args[3 + i * 2] = outcome.Acknowledge ? 1 : 0;
            }
            ct.ThrowIfCancellationRequested();
            total += (int)await database.ScriptEvaluateAsync(FinishPage, [stream], args).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        return total;
    }
}
