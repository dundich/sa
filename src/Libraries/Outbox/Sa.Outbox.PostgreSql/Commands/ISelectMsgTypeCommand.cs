using Npgsql;

namespace Sa.Outbox.PostgreSql.Commands;

internal interface ISelectMsgTypeCommand
{
    Task<IReadOnlyCollection<(long id, string typeName)>> ExecuteAsync(CancellationToken cancellationToken);

    Task<IReadOnlyCollection<(long id, string typeName)>> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);

    Task<string?> ExecuteNameAsync(long id, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);
}
