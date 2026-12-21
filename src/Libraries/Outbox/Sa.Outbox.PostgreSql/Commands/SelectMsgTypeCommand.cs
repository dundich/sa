using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class SelectMsgTypeCommand(
    IPgDataSource dataSource,
    SqlOutboxBuilder sql,
    NpgsqlOutboxReader outboxReader) : ISelectMsgTypeCommand
{
    public async Task<IReadOnlyCollection<(long id, string typeName)>> ExecuteAsync(CancellationToken cancellationToken)
    {
        NpgsqlOutboxReader.TypeReader.Ordinals ordinals = default;
        bool haveOrdinals = false;

        return await dataSource.ExecuteReaderListAsync(sql.SqlSelectType,
            reader =>
            {
                if (!haveOrdinals)
                {
                    ordinals = outboxReader.Type.GetOrdinals(reader);
                    haveOrdinals = true;
                }

                return (id: NpgsqlOutboxReader.TypeReader.GetTypeId(reader, in ordinals),
                        typeName: NpgsqlOutboxReader.TypeReader.GetTypeName(reader, in ordinals));
            }
        , cancellationToken);
    }

    public async Task<IReadOnlyCollection<(long id, string typeName)>> ExecuteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        NpgsqlOutboxReader.TypeReader.Ordinals ordinals = default;
        bool haveOrdinals = false;
        await using var cmd = new NpgsqlCommand(sql.SqlSelectType, connection, transaction);
        await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<(long id, string typeName)> rows = [];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!haveOrdinals)
            {
                ordinals = outboxReader.Type.GetOrdinals(reader);
                haveOrdinals = true;
            }

            rows.Add((NpgsqlOutboxReader.TypeReader.GetTypeId(reader, in ordinals),
                NpgsqlOutboxReader.TypeReader.GetTypeName(reader, in ordinals)));
        }

        return rows;
    }

    public async Task<string?> ExecuteNameAsync(
        long id,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(sql.SqlSelectTypeById, connection, transaction);
        cmd.AddParamTypeId(id);
        await using NpgsqlDataReader reader = await cmd
            .ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);

        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        NpgsqlOutboxReader.TypeReader.Ordinals ordinals = outboxReader.Type.GetOrdinals(reader);
        return NpgsqlOutboxReader.TypeReader.GetTypeName(reader, in ordinals);
    }
}
