using Sa.HybridFileStorage.Domain;
using System.Diagnostics.CodeAnalysis;

namespace Sa.HybridFileStorage;

/// <summary>A parsed identifier retaining the exact key used by the storage.</summary>
public sealed record FileId
{
    private string? _value;
    private string? _name;
    internal string? FormattedKey => _value;

    /// <summary>Original logical address when bound through FromPath. Raw identifiers preserve their exact key.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public FilePath? Address { get; }

    private FileId(string storageType, string basket, FilePath address)
    {
        StorageType = storageType;
        Basket = basket;
        TenantId = address.TenantId;
        Address = address;
    }

    /// <summary>Bind a canonical path to a provider without formatting and reparsing a key.</summary>
    public static FileId FromPath(IFileStorage provider, FilePath address)
    {
        ArgumentNullException.ThrowIfNull(provider);
        string basket = provider.Basket;
        string type = StorageNaming.RequireStorageType(provider.StorageType, nameof(provider));
        if (address.Origin.IsDefault || !address.BasketSpan.SequenceEqual(basket)
            || (basket.Length == 0 && type != "mem") || provider.IdFormat != FileIdFormat.WithoutTimestamp)
        {
            throw new ArgumentException("Expected a canonical path in this provider's basket.", nameof(address));
        }
        return new(type, basket, address);
    }

    /// <inheritdoc/>
    public bool Equals(FileId? other) => ReferenceEquals(this, other)
        || (other is not null && Timestamp == other.Timestamp
            && (Address is { } left && other.Address is { } right
                ? StorageType == other.StorageType && left == right
                : ToString() == other.ToString()));

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(ToString(), Timestamp);

    private FileId(string value, string type, string basket, int tenant, string name, long? timestamp)
    {
        _value = value;
        StorageType = type;
        Basket = basket;
        TenantId = tenant;
        _name = name;
        Timestamp = timestamp;
    }

    /// <summary>The provider scheme.</summary>
    public string StorageType { get; }
    /// <summary>The logical basket, possibly empty for memory storage.</summary>
    public string Basket { get; }
    /// <summary>The tenant encoded in the key.</summary>
    public int TenantId { get; }
    /// <summary>The complete relative name, including numeric directories.</summary>
    public string FileName => _name ??= Address!.Value.Path;
    /// <summary>Partition timestamp in Unix seconds, if present.</summary>
    public long? Timestamp { get; }

    /// <summary>Parses a key. Auto preserves numeric folders on every provider.</summary>
    public static FileId Parse(string value, FileIdFormat format = FileIdFormat.Auto)
        => TryParse(value, out var id, format) ? id : throw new FormatException("Invalid storage file ID.");

    /// <summary>Parses without I/O. Specify WithTimestamp only for legacy keys.</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out FileId? id, FileIdFormat format = FileIdFormat.Auto)
    {
        id = null;
        if (string.IsNullOrWhiteSpace(value) || !Enum.IsDefined(format)) return false;
        int separator = value.IndexOf(FileIdParser.SchemeSeparator, StringComparison.Ordinal);
        if (separator <= 0) return false;

        string type = value[..separator];
        if (format == FileIdFormat.Auto)
            format = FileIdFormat.WithoutTimestamp;

        // The legacy empty memory basket emits mem://tenant/name, without a basket slash.
        string key = value;
        if (type == "mem" && value.Length > 6 && char.IsAsciiDigit(value[6]))
            key = value.Insert(6, "/");

        if (!FileIdParser.TryParse(key, format, out var basket, out int tenant, out long timestamp, out var name)
            || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        try
        {
            StorageNaming.RequireStorageType(type, nameof(value));
            if (type != "mem" || basket.Length != 0)
                StorageNaming.ValidateBasket(basket, nameof(value));
        }
        catch (ArgumentException)
        {
            return false;
        }

        id = new(value, type, basket, tenant, name, format == FileIdFormat.WithTimestamp ? timestamp : null);
        return true;
    }

    /// <summary>Returns the original key, suitable for persistence.</summary>
    public override string ToString() => _value ??= Address!.Value.ProviderKey(StorageType);
}
