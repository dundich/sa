using System.Collections.Concurrent;

namespace Sa.Outbox.PostgreSql.Commands;

/// <summary>
/// Splits error inserts into bounded chunks and caches their generated SQL.
/// SqlError binds four indexed parameters per row (4096 at the default limit).
/// FinishDeliveryCommand shares the row limit but uses a single fixed SQL template.
///
/// At the default limit the cache has at most 79 distinct sizes (64 multiples of 16
/// plus remainders 1–15). Concurrent callers can safely share a splitter.
/// </summary>
internal sealed class SqlCacheSplitter(Func<int, string> genSql)
{
    /// <summary>
    /// Maximum number of rows a single SQL chunk may cover. Shared with
    /// <c>BatchParams.MaxIndex</c>: the parameter-name cache pre-allocates names for
    /// indexes below this value, and a chunk at or above it silently falls back to
    /// per-parameter string interpolation — so the two must never diverge, and the
    /// single constant makes that impossible by construction.
    /// </summary>
    public const int DefaultMaxLen = 1024;
    private readonly ConcurrentDictionary<int, string> _sqlCache = [];

    /// <summary>
    /// Returns an enumeration of (sql, length) pairs that together cover the requested
    /// number of elements. Each pair represents one database round-trip: the caller
    /// slices the input collection and executes the SQL with the corresponding slice.
    /// </summary>
    /// <param name="len">Total number of elements to cover. Must be positive.</param>
    /// <param name="maxLen">Maximum chunk size in elements. Defaults to <see cref="DefaultMaxLen"/>.</param>
    /// <returns>
    /// Sequence of tuples where each element is <c>(sqlTemplate, count)</c>.
    /// All lengths are positive; every length except possibly the last is a multiple of 16.
    /// The sum of all lengths equals <paramref name="len"/>.
    /// </returns>
    public IEnumerable<(string sql, int length)> GetSql(int len, int maxLen = DefaultMaxLen)
    {
        if (len <= 0)
        {
            yield break;
        }

        int multipleOf16 = len / 16 * 16;

        if (multipleOf16 > maxLen)
        {
            int multipleOfMax = multipleOf16 / maxLen;

            for (int i = 0; i < multipleOfMax; i++)
            {
                yield return GetOrAdd(maxLen);
            }

            int rest = multipleOf16 - multipleOfMax * maxLen;

            if (rest > 0)
            {
                yield return GetOrAdd(rest);
            }
        }
        else if (multipleOf16 > 0)
        {
            yield return GetOrAdd(multipleOf16);
        }

        int diff = len - multipleOf16;

        if (diff > 0)
        {
            yield return GetOrAdd(diff);
        }
    }

    /// <summary>
    /// Retrieves a cached SQL template for the given length or generates and caches a new one.
    /// </summary>
    private (string, int) GetOrAdd(int len)
    {
        string sql = _sqlCache.GetOrAdd(len, k => genSql(k));

        return (sql, len);
    }
}
