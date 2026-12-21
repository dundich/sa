using Npgsql;

namespace Sa.Outbox.PostgreSql.Services;

internal interface IOutboxMsgTypeRepository
{
    Task<int> InsertAsync(long id, string typeName, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(CancellationToken cancellationToken);
    Task<int> InsertAsync(long id, string typeName, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<(long id, string typeName)>> SelectAll(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);
    Task<string?> SelectNameAsync(long id, NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken);
}
