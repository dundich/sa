using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Extensions;
using Sa.Outbox.PostgreSql.SqlBuilder;

namespace Sa.Outbox.PostgreSql.Commands;

internal sealed class ErrorDeliveryCommand(
    IPgDataSource dataSource,
    SqlOutboxBuilder sqlTemplate) : IErrorDeliveryCommand
{

    private readonly SqlCacheSplitter sqlCache = new(len => sqlTemplate.SqlError(len));

    public async Task<IReadOnlyDictionary<Exception, ErrorInfo>> ExecuteAsync(
        ReadOnlyMemory<IOutboxContext> messages,
        CancellationToken cancellationToken)
    {
        // rows       — one entry per distinct __error$ row, i.e. what actually gets INSERTed.
        // byException — every message's exception mapped to the row it belongs to, which is the
        //               contract callers use to fill in task.error_id.
        Dictionary<ErrorKey, ErrorRow> rows = new(messages.Length);
        Dictionary<Exception, ErrorInfo> byException = new(messages.Length);

        GroupByException(messages.Span, rows, byException);

        int len = rows.Count;

        if (len == 0) return byException;

        ErrorRow[] errorArray = [.. rows.Values];

        int startIndex = 0;

        foreach ((string sql, int count) in sqlCache.GetSql(len))
        {
            await dataSource.ExecuteNonQueryAsync(sql,
                cmd => Fill(cmd, errorArray, startIndex, count),
                cancellationToken);

            startIndex += count;
        }

        return byException;
    }

    private static void Fill(
        NpgsqlCommand command,
        ErrorRow[] errorArray,
        int start,
        int count)
    {
        int i = 0;

        foreach (ErrorRow row in errorArray.AsSpan(start, count))
        {
            //(error_id, error_type, error_message, error_created_at)
            command.AddParamErrorId(row.Info.ErrorId, i);
            command.AddParamTypeName(row.Info.TypeName, i);
            command.AddParamStatusMessage(row.ErrorMessage, i);
            command.AddParamCreatedAt(row.Info.CreatedAt, i);
            i++;
        }
    }

    internal static string GetErrorMessage(Exception exception)
    {
        // Compose a compact error description without the stack trace.
        // Format: "FullTypeName: Message" (+ inner exception chain).
        var sb = new System.Text.StringBuilder();
        sb.Append(exception.GetType().FullName ?? exception.GetType().Name);
        sb.Append(": ");
        sb.Append(exception.Message);

        Exception? inner = exception.InnerException;
        while (inner != null)
        {
            sb.Append(" -> ");
            sb.Append(inner.GetType().Name);
            sb.Append(": ");
            sb.Append(inner.Message);
            inner = inner.InnerException;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Splits the batch into the distinct <c>__error$</c> rows to log and the per-exception lookup
    /// callers need to fill in <c>task.error_id</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The primary key of an <c>__error$</c> row is <c>(error_id, error_created_at)</c> — see
    /// <c>SqlTemplate</c> — where <c>error_id</c> is a hash of the compact error message and
    /// <c>error_created_at</c> is truncated to the day. Grouping therefore has to use exactly that
    /// key. <c>ON CONFLICT DO NOTHING</c> arbitrates a row only against rows that already exist; it
    /// does not arbitrate between rows of the same statement, so two entries sharing a key inside one
    /// INSERT still raise a duplicate-key error.
    /// </para>
    /// <para>
    /// Grouping by the exception <em>instance</em> — what <see cref="Dictionary{TKey,TValue}"/> does
    /// by default, since <see cref="Exception"/> does not override equality — missed precisely that
    /// case: two separate instances carrying the same type and message produced the same
    /// <c>error_id</c> twice in one statement.
    /// </para>
    /// <para>
    /// The day is part of the key, so the same error on two different days stays two rows and a
    /// batch spanning midnight loses nothing. Every context still maps to the row it belongs to, so
    /// all of them get their <c>task.error_id</c> filled in.
    /// </para>
    /// </remarks>
    internal static void GroupByException(
        ReadOnlySpan<IOutboxContext> messages,
        Dictionary<ErrorKey, ErrorRow> rows,
        Dictionary<Exception, ErrorInfo> byException)
    {
        foreach (var message in messages)
        {
            if (message.Exception is null) continue;

            // Compose the compact text once (M5): it feeds both the stored row — written verbatim
            // to error_message — and the error_id hash. The old path built GetErrorMessage here and
            // again in Fill, doubling the exception→text walk on the __error$ write path.
            string errorMessage = GetErrorMessage(message.Exception);

            ErrorInfo info = new()
            {
                ErrorId = ErrorIdOf(errorMessage),
                TypeName = message.Exception.GetType().Name,
                CreatedAt = message.DeliveryResult.CreatedAt.StartOfDay(),
            };

            var key = new ErrorKey(info.ErrorId, info.CreatedAt);

            if (!rows.ContainsKey(key))
                rows[key] = new ErrorRow(message.Exception, errorMessage, info);

            byException[message.Exception] = info;
        }
    }

    /// <summary>The <c>__error$</c> primary key: <c>(error_id, error_created_at)</c>.</summary>
    internal readonly record struct ErrorKey(long ErrorId, DateTimeOffset CreatedAt);

    /// <summary>One <c>__error$</c> row: the exception the row is keyed by, the pre-composed error
    /// text (written verbatim to <c>error_message</c>), and the stored values.</summary>
    internal readonly record struct ErrorRow(Exception Exception, string ErrorMessage, ErrorInfo Info);

    /// <summary>
    /// Maps the compact error text onto its stored <c>error_id</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The column is a <c>BIGINT</c> and the design treats a single 32-bit Murmur3 as the whole
    /// identifier. That had two defects. A text hashing to exactly <c>0</c> would collide with the
    /// column's "no error" value — <c>task.error_id</c> defaults to 0 and the tracker reports a
    /// delivery as having no error unless the id is greater than 0. And two distinct errors whose
    /// texts hashed alike on the same day produced one <c>(error_id, error_created_at)</c> primary
    /// key, so the batch silently stored only the first text under both. The 63 positive bits are
    /// filled from two hashes with distinct seeds, and 0 is folded onto 1.
    /// </para>
    /// <para>
    /// The mapping is a pure function of the text, so every process and deployment derives the
    /// same id. Rows written by earlier versions keep their 32-bit ids — nothing recomputes a
    /// stored id — and the only effect of the change is that a same-day duplicate reported across
    /// an upgrade lands as a second row with the wider id instead of being deduplicated.
    /// </para>
    /// </remarks>
    internal static long ErrorIdOf(string errorMessage)
        => Combine(errorMessage.GetMurmurHash3(seed: 0x9E3779B9), errorMessage.GetMurmurHash3());

    /// <summary>Combines the two hash halves into a positive identifier; <c>0</c> becomes <c>1</c>.</summary>
    internal static long Combine(uint high, uint low)
    {
        long id = ((long)(high & 0x7FFFFFFF) << 32) | low;
        return id == 0 ? 1 : id;
    }

    /// <summary>
    /// Hash of the compact error text, for callers that do not have the text at hand (test pins).
    /// The production path computes the text once in <see cref="GroupByException"/> and derives
    /// the id from it directly — do not route production through this helper, it would compose
    /// the text twice (M5).
    /// </summary>
    internal static long GetErrorMessageHash(Exception exception)
    {
        // Hash the same compact representation used in GetErrorMessage so that
        // identical errors produce the same hash even across deployments.
        return ErrorIdOf(GetErrorMessage(exception));
    }
}
