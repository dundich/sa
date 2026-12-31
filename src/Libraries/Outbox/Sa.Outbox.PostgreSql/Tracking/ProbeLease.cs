using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.Outbox.PostgreSql.Tracking;

internal interface IProbeLease : IAsyncDisposable
{
    Task<bool> AcquireAsync(long now, CancellationToken ct);
}

/// <summary>A session lock lives on a dedicated, unpooled clone. No transaction spans samples.</summary>
internal sealed class ProbeLease(IPgDataSource source, string identity) : IProbeLease
{
    private NpgsqlConnection? _session;
    private long _nextAttempt;

    public async Task<bool> AcquireAsync(long now, CancellationToken ct)
    {
        if (_session != null)
        {
            await using var check = new NpgsqlCommand("SELECT 1", _session);
            await check.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return true;
        }
        if (now < _nextAttempt) return false;
        _nextAttempt = now + 5;
        await using var pooled = await source.OpenDbConnectionAsync(ct).ConfigureAwait(false);
        var options = new NpgsqlConnectionStringBuilder(pooled.ConnectionString)
        {
            Pooling = false,
            Multiplexing = false,
            Enlist = false,
            KeepAlive = 5
        };
        var connection = pooled.CloneWith(options.ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@name,0))", connection);
            cmd.Parameters.AddWithValue("name", "sa.outbox.metrics:" + identity);
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true) return false;
            _session = connection;
            return true;
        }
        finally
        {
            if (_session == null) await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _session, null) is { } connection)
            await connection.DisposeAsync().ConfigureAwait(false);
    }
}
