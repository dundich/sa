using Sa.Extensions;
using System.Buffers.Binary;

namespace Sa.Outbox.PostgreSql.Commands;

/// <summary>Stable identity within a provider and table. The low 64 bits preserve the full sequence.</summary>
internal sealed class PgMessageIdentity
{
    private readonly ulong _scope;

    internal PgMessageIdentity(string providerKey, string table)
    {
        string scope = $"postgresql\0{providerKey}\0{table}";
        _scope = ((ulong)scope.GetMurmurHash3() << 32) | scope.GetMurmurHash3(1);
    }

    internal Guid ToOutboxId(long sequence)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, _scope);
        BinaryPrimitives.WriteInt64BigEndian(bytes[8..], sequence);
        return new Guid(bytes, bigEndian: true);
    }

    internal static long Sequence(Guid outboxId)
    {
        Span<byte> bytes = stackalloc byte[16];
        outboxId.TryWriteBytes(bytes, bigEndian: true, out _);
        return BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
    }
}
