using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class SelectTenantCommand(
    IPgDataSource dataSource,
    SqlOutboxBuilder sql) : ISelectTenantCommand
{
    public async Task<IReadOnlyCollection<int>> ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            // SqlSelectTenant projects exactly one column, so its ordinal is always 0 —
            // no per-row GetOrdinal scan and no settings lookup are needed here.
            return await dataSource.ExecuteReaderListAsync(sql.SqlSelectTenant,
                reader => reader.GetInt32(0),
                cancellationToken);
        }
        // A fresh deployment before the first migration has neither the schema nor the table;
        // both mean "no tenants yet" to the callers (delivery loop, backlog gauges, migrations).
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable
            or PostgresErrorCodes.InvalidSchemaName)
        {
            return [];
        }
    }
}
