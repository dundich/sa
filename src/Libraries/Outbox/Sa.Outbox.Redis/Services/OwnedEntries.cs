using Sa.Outbox.Redis.Commands;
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

    private const string RenewSelected = """
        local ids = {}
        for i = 3, #ARGV do
            local rows = redis.call('XPENDING', KEYS[1], ARGV[1], ARGV[i], ARGV[i], 1)
            if #rows == 1 and rows[1][2] == ARGV[2] then ids[#ids+1] = ARGV[i] end
        end
        local renewed = {}
        if #ids > 0 then
            ids[#ids+1] = 'JUSTID'
            renewed = redis.call('XCLAIM', KEYS[1], ARGV[1], ARGV[2], 0, unpack(ids))
        end
        """;

    private static RedisValue[] SelectPage<TMessage>(OutboxMessageFilter filter,
        ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages)
    {
        var args = new RedisValue[2 + messages.Length];
        args[0] = filter.ConsumerGroupId;
        args[1] = RedisOutboxGroupRegistry.ConsumerName(filter.TransactId);
        for (int i = 0; i < messages.Length; i++)
            args[i + 2] = RedisStreamId.ToStreamId(messages.Span[i].RentToken);
        return args;
    }

    internal static async Task<int> RenewBatchAsync<TMessage>(IDatabase database, RedisKey stream,
        OutboxMessageFilter filter, ReadOnlyMemory<IOutboxContextOperations<TMessage>> messages, CancellationToken ct)
    {
        int total = 0;
        for (int start = 0; start < messages.Length; start += PageSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(PageSize, messages.Length - start);
            var args = SelectPage(filter, messages.Slice(start, count));
            total += (int)await database.ScriptEvaluateAsync(RenewSelected + "\nreturn #renewed", [stream], args).ConfigureAwait(false);
        }
        return total;
    }

    // Before handing off a mixed or slow batch, keep only the IDs actually renewed by XCLAIM.
    // Failed poison handlers can leave extra entries under this transaction.
    internal static async Task<int> RefreshOwnedAsync<TMessage>(IDatabase database, RedisKey stream,
        OutboxMessageFilter filter, Memory<IOutboxContextOperations<TMessage>> messages, CancellationToken ct)
    {
        int kept = 0;
        for (int start = 0; start < messages.Length; start += PageSize)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(PageSize, messages.Length - start);
            var args = SelectPage<TMessage>(filter, messages.Slice(start, count));
            var result = await database.ScriptEvaluateAsync(RenewSelected + "\nreturn renewed", [stream], args).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var ids = (RedisValue[]?)result ?? throw new InvalidDataException("Missing Redis renewal ids.");
            if (ids.Length == 0) continue;
            var owned = ids.Length == count ? null : new HashSet<RedisValue>(ids);
            for (int i = 0; i < count; i++)
            {
                if (owned is null || owned.Contains(args[i + 2]))
                    messages.Span[kept++] = messages.Span[start + i];
            }
        }
        return kept;
    }

    // Read the original bytes only on permanent failure. Consumers can mutate the
    // deserialized object. FinishPage checks ownership again after the external handler.
    private const string ReadPayload = """
        local pending = redis.call('XPENDING', KEYS[1], ARGV[1], ARGV[3], ARGV[3], 1)
        if #pending == 0 or pending[1][2] ~= ARGV[2] then return false end
        local rows = redis.call('XRANGE', KEYS[1], ARGV[3], ARGV[3])
        if #rows == 0 then return false end
        local fields = rows[1][2]
        for i = 1, #fields, 2 do
            if fields[i] == ARGV[4] then return fields[i+1] end
        end
        return ''
        """;

    internal static async Task<byte[]?> ReadPayloadAsync(IDatabase database, RedisKey stream,
        OutboxMessageFilter filter, RedisValue id)
        => (byte[]?)await database.ScriptEvaluateAsync(ReadPayload, [stream],
            [filter.ConsumerGroupId, RedisOutboxGroupRegistry.ConsumerName(filter.TransactId), id, RedisOutboxFields.Payload]).ConfigureAwait(false);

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
        local confirmed = retained
        if #ack > 0 then confirmed = confirmed + redis.call('XACK', KEYS[1], ARGV[1], unpack(ack)) end
        if retained == 0 then
            local pending = redis.call('XPENDING', KEYS[1], ARGV[1], '-', '+', 1, ARGV[2])
            if #pending == 0 then
                -- An ACL denying housekeeping must not turn a committed XACK into a failed finish.
                redis.pcall('XGROUP', 'DELCONSUMER', KEYS[1], ARGV[1], ARGV[2])
            end
        end
        return confirmed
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
                [filter.ConsumerGroupId, RedisOutboxGroupRegistry.ConsumerName(filter.TransactId), start, PageSize]).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var page = (RedisResult[]?)response ?? throw new InvalidDataException("Missing Redis renewal result.");
            total += (int)page[0];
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
            args[1] = RedisOutboxGroupRegistry.ConsumerName(filter.TransactId);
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
