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

        // Read the open connection directly. Never retain caller connection strings.
        if (!Matches(_outbox, connection.Host, connection.Port, connection.Database))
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
