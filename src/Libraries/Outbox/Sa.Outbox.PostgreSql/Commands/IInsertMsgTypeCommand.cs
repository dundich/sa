using Npgsql;

namespace Sa.Outbox.PostgreSql.Commands;

internal interface IInsertMsgTypeCommand
{
    Task<int> ExecuteAsync(long id, string typeName, CancellationToken cancellationToken);

    Task<int> ExecuteAsync(long id, string typeName, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);
}
