using Npgsql;
using Sa.Data.PostgreSql;

namespace Sa.Outbox.PostgreSql.Services;

/// <summary>
/// Default <see cref="IPgOutboxDatabaseGuard"/>: compares the (host, port, database) identity of the
/// transaction's connection with the identity of the Outbox data source.
/// </summary>
internal sealed class PgOutboxDatabaseGuard : IPgOutboxDatabaseGuard
{
    private readonly NpgsqlConnectionStringBuilder _outbox;

    public PgOutboxDatabaseGuard(IPgDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _outbox = new NpgsqlConnectionStringBuilder(dataSource.GetConnectionString());
    }

    public void EnsureSameDatabase(NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        NpgsqlConnection connection = transaction.Connection
            ?? throw new InvalidOperationException(
                "The supplied transaction is not associated with a connection.");

        // Multi-host connections expose only the selected server via Host/Port. Compare
        // the configured endpoints instead. Never cache caller credentials or accept a
        // foreign list merely because it shares one host with the Outbox.
        var configured = _outbox.Host?.Contains(',') == true
            ? new NpgsqlConnectionStringBuilder(connection.ConnectionString)
            : null;
        if (!Matches(_outbox, configured?.Host ?? connection.Host, configured?.Port ?? connection.Port, connection.Database))
        {
            throw new InvalidOperationException(
                "The supplied transaction belongs to a different database than the Outbox. " +
                $"Outbox: Host={_outbox.Host};Port={_outbox.Port};Database={_outbox.Database}. " +
                $"Transaction: Host={connection.Host};Port={connection.Port};Database={connection.Database}.");
        }
    }

    internal static bool Matches(NpgsqlConnectionStringBuilder source, string? host, int port, string database)
        => source.Port == port
            && string.Equals(source.Host, host, StringComparison.OrdinalIgnoreCase)
            && string.Equals(source.Database ?? source.Username ?? Environment.UserName, database, StringComparison.Ordinal);
}
