using Npgsql;
using Sa.Outbox.PostgreSql.Commands;

namespace Sa.Outbox.PostgreSql.Services;


internal sealed class OutboxMsgTypeRepository(
    IInsertMsgTypeCommand insertCmd,
    ISelectMsgTypeCommand selectCmd
    ) : IOutboxMsgTypeRepository
{
    public Task<int> InsertAsync(long id, string typeName, CancellationToken cancellationToken)
        => insertCmd.ExecuteAsync(id, typeName, cancellationToken);

    public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(CancellationToken cancellationToken)
        => selectCmd.ExecuteAsync(cancellationToken);

    public Task<int> InsertAsync(long id, string typeName, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
        => insertCmd.ExecuteAsync(id, typeName, connection, transaction, cancellationToken);

    public Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
        => selectCmd.ExecuteAsync(connection, transaction, cancellationToken);

    public Task<string?> SelectNameAsync(long id, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
        => selectCmd.ExecuteNameAsync(id, connection, transaction, cancellationToken);
}
