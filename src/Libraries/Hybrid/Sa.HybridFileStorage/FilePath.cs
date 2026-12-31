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
        Basket = basket;
        TenantId = tenantId;
        Path = FileBasket.Normalize(path);
    }

    private FilePath(ReadOnlySpan<char> basket, int tenantId, ReadOnlySpan<char> path)
    {
        Basket = basket.ToString();
        TenantId = tenantId;
        Path = path.ToString();
    }

    internal FilePath(FileReference file)
    {
        Basket = file.Basket.Name;
        TenantId = file.Basket.TenantId;
        Path = file.Path;
    }

    /// <summary>Logical basket name.</summary>
    public string Basket { get; }

    /// <summary>Tenant owning the path.</summary>
    public int TenantId { get; }

    /// <summary>Normalized file path relative to the tenant root.</summary>
    public string Path { get; }

    /// <summary>Formats the address as basket/tenant/path using invariant decimal digits.</summary>
    public override string ToString()
    {
        if (Path is null) throw new InvalidOperationException("Uninitialized file path.");
        Span<char> middle = stackalloc char[12];
        middle[0] = '/';
        TenantId.TryFormat(middle[1..], out int written, provider: CultureInfo.InvariantCulture);
        middle[written + 1] = '/';
        return string.Concat(Basket, middle[..(written + 2)], Path);
    }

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

    /// <summary>Parses a canonical basket/tenant/path address.</summary>
    public static FilePath Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return TryParse(value, out var address) ? address : throw new FormatException("Expected basket/tenant/path.");
    }

    /// <summary>Tries to parse a canonical address without a provider scheme.</summary>
    public static bool TryParse(string? value, out FilePath address)
    {
        address = default;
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
        if ((!basket.IsEmpty && StorageNaming.BasketError(basket) is not null) || text.Contains('\\') || !FileBasket.IsValidPath(path))
            return false;

        address = new FilePath(basket, tenantId, path);
        return true;
    }
}
