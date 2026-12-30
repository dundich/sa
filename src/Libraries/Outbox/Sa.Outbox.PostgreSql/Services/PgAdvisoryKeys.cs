namespace Sa.Outbox.PostgreSql.Services;

/// <summary>
/// Advisory-lock keys of the outbox, and the hash they are derived from.
/// </summary>
/// <remarks>
/// Group cursors take an exclusive bigint lock. Publishers take a two-int part lock.
/// Provider-owned transactions also hold a shared negative bigint encoding the last
/// sequence value before COPY. The loader groups the two shared locks by backend PID.
/// All locks are transaction-scoped, including under transaction pooling.
/// </remarks>
internal static class PgAdvisoryKeys
{
    /// <summary>
    /// First key of the publisher's two-int lock form ("SA"). Must not be 0 or -1, which are what the
    /// single-int form of the cursor lock degenerates to.
    /// </summary>
    internal const int PublishPartNamespace = 0x5341;

    /// <summary>
    /// Common key for provider-owned publications, external transactions and the loader.
    /// </summary>
    internal static int ForPart(int tenantId, string part) => Fnv($"part:{tenantId}:{part}");

    /// <summary>
    /// 32-bit FNV-1a over UTF-16 code units. Not a security hash — only a stable, cheap mapping of a
    /// name to a lock key. Two different names may collide; a collision merely serializes two
    /// unrelated publishers, it cannot lose data.
    /// </summary>
    internal static int Fnv(string value)
    {
        uint hash = 0xffffffff;
        foreach (char c in value)
        {
            hash ^= c;
            for (int i = 0; i < 8; i++)
            {
                hash = hash >> 1 ^ ((hash & 1) != 0 ? 0xA6BCD5B9u : 0);
            }
        }
        return (int)(hash ^ 0xffffffff);
    }
}
