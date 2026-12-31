namespace Sa.HybridFileStorage;

/// <summary>Either a basket name or the complete canonical key retained by a parsed address.</summary>
internal readonly struct PathOrigin
{
    private readonly string _source;
    // At most 63 basket characters, two slashes and ten decimal tenant digits.
    private readonly ushort _basketLength;
    internal ushort PathOffset { get; }
    internal int TenantId { get; }

    internal PathOrigin(string basket, int tenantId) : this(basket, tenantId, basket.Length, 0) { }

    internal PathOrigin(string source, int tenantId, int basketLength, int pathOffset)
    {
        _source = source;
        _basketLength = checked((ushort)basketLength);
        PathOffset = checked((ushort)pathOffset);
        TenantId = tenantId;
    }

    internal bool IsDefault => _source is null;
    internal string? Key => PathOffset == 0 ? null : _source;
    internal ReadOnlySpan<char> BasketSpan => _source.AsSpan(0, _basketLength);
    internal string Basket => PathOffset == 0 ? _source : _source[.._basketLength];

    internal bool SameScope(PathOrigin other)
        => TenantId == other.TenantId && BasketSpan.SequenceEqual(other.BasketSpan);

    internal int ScopeHashCode() => HashCode.Combine(TenantId, string.GetHashCode(BasketSpan, StringComparison.Ordinal));
}
