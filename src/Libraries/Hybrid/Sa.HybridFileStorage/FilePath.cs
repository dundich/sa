using System.Globalization;
using System.Text.Json.Serialization;

namespace Sa.HybridFileStorage;

/// <summary>Provider-independent file address. The empty basket is supported. The default value is invalid.</summary>
public readonly record struct FilePath
{
    /// <summary>Creates a logical address and normalizes relative path separators.</summary>
    [JsonConstructor]
    public FilePath(string basket, int tenantId, string path)
    {
        ArgumentNullException.ThrowIfNull(basket);
        if (basket.Length != 0) StorageNaming.ValidateBasket(basket, nameof(basket));
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        Origin = new(basket, tenantId);
        _relativePath = FileBasket.Normalize(path);
    }

    private readonly string? _relativePath;
    internal PathOrigin Origin { get; }
    internal string PathSource => _relativePath ?? Origin.Key ?? throw new InvalidOperationException("Uninitialized file path.");

    internal FilePath(PathOrigin origin, string? path)
    {
        Origin = origin;
        _relativePath = path;
    }

    /// <summary>Logical basket name. Use BasketSpan to read a parsed name without copying it.</summary>
    public string Basket => Origin.IsDefault ? throw new InvalidOperationException("Uninitialized file path.") : Origin.Basket;

    /// <summary>Tenant owning the path.</summary>
    public int TenantId => Origin.TenantId;

    /// <summary>Normalized relative path. Use PathSpan to read a parsed path without copying it.</summary>
    public string Path => PathSource[Origin.PathOffset..];

    /// <summary>View of the basket name without allocating a substring.</summary>
    [JsonIgnore]
    public ReadOnlySpan<char> BasketSpan => Origin.BasketSpan;

    /// <summary>View of the relative path without allocating a substring.</summary>
    [JsonIgnore]
    public ReadOnlySpan<char> PathSpan => (_relativePath ?? Origin.Key).AsSpan(Origin.PathOffset);

    /// <summary>Relative path backed by the same string, suitable for asynchronous provider APIs.</summary>
    [JsonIgnore]
    public ReadOnlyMemory<char> PathMemory => (_relativePath ?? Origin.Key).AsMemory(Origin.PathOffset);

    /// <inheritdoc/>
    public bool Equals(FilePath other) => Origin.SameScope(other.Origin) && PathSpan.SequenceEqual(other.PathSpan);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Origin.ScopeHashCode(), string.GetHashCode(PathSpan, StringComparison.Ordinal));

    /// <summary>Formats the address as basket/tenant/path using invariant decimal digits.</summary>
    public override string ToString()
    {
        if (Origin.Key is { } key) return key;
        if (Origin.IsDefault) throw new InvalidOperationException("Uninitialized file path.");
        Span<char> middle = stackalloc char[12];
        middle[0] = '/';
        TenantId.TryFormat(middle[1..], out int written, provider: CultureInfo.InvariantCulture);
        middle[written + 1] = '/';
        return string.Concat(Basket, middle[..(written + 2)], Path);
    }

    internal void WriteProviderKey(Span<char> buffer, string type, out int written)
    {
        bool fit = BasketSpan.IsEmpty
            ? buffer.TryWrite(CultureInfo.InvariantCulture, $"{type}://{TenantId}/{PathSpan}", out written)
            : buffer.TryWrite(CultureInfo.InvariantCulture, $"{type}://{BasketSpan}/{TenantId}/{PathSpan}", out written);
        if (!fit) throw new ArgumentException("Provider key buffer too short.", nameof(buffer));
    }

    internal string ProviderKey(string type)
        => BasketSpan.IsEmpty
            ? string.Create(CultureInfo.InvariantCulture, $"{type}://{TenantId}/{PathSpan}")
            : string.Create(CultureInfo.InvariantCulture, $"{type}://{BasketSpan}/{TenantId}/{PathSpan}");

    internal static string Format(string basket, int tenantId, PathSegments path)
    {
        int digits = 1;
        for (int n = tenantId; n >= 10; n /= 10) digits++;
        int length = checked(basket.Length + digits + 2 + path.Length);
        return string.Create(length, (basket, tenantId, path), static (span, state) =>
        {
            state.basket.CopyTo(span);
            span = span[state.basket.Length..];
            span[0] = '/';
            state.tenantId.TryFormat(span[1..], out int written, provider: CultureInfo.InvariantCulture);
            span[written + 1] = '/';
            state.path.WriteTo(span[(written + 2)..]);
        });
    }

    /// <summary>Parses a canonical basket/tenant/path address, retaining the original string without copying its components.</summary>
    public static FilePath Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return TryParse(value, out var address) ? address : throw new FormatException("Expected basket/tenant/path.");
    }

    /// <summary>Tries to parse a canonical address without a provider scheme.</summary>
    public static bool TryParse(string? value, out FilePath address)
    {
        address = default;
        if (value is null) return false;
        var text = value.AsSpan();
        int first = text.IndexOf('/');
        if (first < 0) return false;
        var rest = text[(first + 1)..];
        int second = rest.IndexOf('/');
        if (second <= 0 || rest[second - 1] == '\0' || (second > 1 && rest[0] == '0')
            || !int.TryParse(rest[..second], NumberStyles.None, CultureInfo.InvariantCulture, out int tenantId))
        {
            return false;
        }

        var basket = text[..first];
        var path = rest[(second + 1)..];
        if ((!basket.IsEmpty && StorageNaming.BasketError(basket) is not null) || path.Contains('\\') || !FileBasket.IsValidPath(path))
            return false;

        address = new FilePath(new PathOrigin(value, tenantId, first, first + second + 2), null);
        return true;
    }
}
