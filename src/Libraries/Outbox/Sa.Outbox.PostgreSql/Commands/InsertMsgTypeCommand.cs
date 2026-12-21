using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class InsertMsgTypeCommand(
    IPgDataSource dataSource,
    SqlOutboxBuilder template) : IInsertMsgTypeCommand
{
    public Task<int> ExecuteAsync(long id, string typeName, CancellationToken cancellationToken)
    {
        return dataSource.ExecuteNonQueryAsync(template.SqlInsertType
            , cmd => cmd
                .AddParamTypeId(id)
                .AddParamTypeName(typeName)
            , cancellationToken);
    }

    public async Task<int> ExecuteAsync(
        long id,
        string typeName,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(template.SqlInsertType, connection, transaction);
        cmd.AddParamTypeId(id).AddParamTypeName(typeName);
        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
