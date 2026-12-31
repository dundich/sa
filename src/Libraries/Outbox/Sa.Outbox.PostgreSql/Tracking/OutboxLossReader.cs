using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using System.Runtime.CompilerServices;

namespace Sa.Outbox.PostgreSql.Tracking;

internal sealed class OutboxLossReader(IPgDataSource source, PgOutboxSettings settings) : IOutboxLossReader
{
    internal static string Name(PgOutboxSettings settings)
        => settings.TableSettings.DatabaseSchemaName.EscapeIdentifier() + "." + settings.Partitions.LostName(settings.TableSettings).EscapeIdentifier();

    public async IAsyncEnumerable<OutboxLoss> EnumerateAsync(OutboxLossQuery? query = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        query ??= new();
        await using var db = await source.OpenDbConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT to_regclass(@name) IS NOT NULL", db);
        cmd.Parameters.AddWithValue("name", Name(settings));
        if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true) yield break;
        var clauses = new List<string>();
        void Match(string field, object? value, string comparison = "=")
        {
            if (value == null) return;
            string parameter = "p" + clauses.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            clauses.Add($"{field}{comparison}@{parameter}");
            cmd.Parameters.AddWithValue(parameter, value);
        }
        Match("tenant_id", query.TenantId);
        Match("consumer_group", query.ConsumerGroup);
        Match("msg_part", query.Part);
        Match("msg_type", query.MessageTypeId);
        Match("source", query.Source);
        Match("reason", query.Reason);
        Match("detected_at", CeilingSecond(query.From), ">=");
        Match("detected_at", CeilingSecond(query.Until), "<");
        string where = clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
        cmd.CommandText = $"""
            SELECT tenant_id,consumer_group,msg_part,msg_type,period_start,period_end,source,reason,lost_count,detected_at
            FROM {Name(settings)}{where} ORDER BY detected_at,loss_id
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new OutboxLoss
            {
                TenantId = reader.GetInt32(0),
                ConsumerGroup = reader.GetString(1),
                Part = reader.GetString(2),
                MessageTypeId = reader.GetInt64(3),
                PeriodStart = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(4)),
                PeriodEnd = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)),
                Source = reader.GetString(6),
                Reason = reader.GetString(7),
                LostCount = reader.GetInt64(8),
                DetectedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(9))
            };
        }
    }

    // Both >= and < compare integral stored seconds with the first second at or after the bound.
    private static long? CeilingSecond(DateTimeOffset? bound)
        => bound is { } time ? time.ToUnixTimeSeconds() + (time.UtcTicks % TimeSpan.TicksPerSecond == 0 ? 0 : 1) : null;
}
