using System.Diagnostics.CodeAnalysis;

namespace Sa.HybridFileStorage;

/// <summary>A parsed identifier retaining the exact key used by the storage.</summary>
public sealed record FileId
{
    private readonly string _value;

    private FileId(string value, string type, string basket, int tenant, string name, long? timestamp)
    {
        _value = value;
        StorageType = type;
        Basket = basket;
        TenantId = tenant;
        FileName = name;
        Timestamp = timestamp;
    }

    /// <summary>The provider scheme.</summary>
    public string StorageType { get; }
    /// <summary>The logical basket, possibly empty for memory storage.</summary>
    public string Basket { get; }
    /// <summary>The tenant encoded in the key.</summary>
    public int TenantId { get; }
    /// <summary>The complete relative name, including numeric directories.</summary>
    public string FileName { get; }
    /// <summary>Partition timestamp in Unix seconds, if present.</summary>
    public long? Timestamp { get; }

    /// <summary>Parses a key. Auto treats only the default pg scheme as timestamped.</summary>
    public static FileId Parse(string value, FileIdFormat format = FileIdFormat.Auto)
        => TryParse(value, out var id, format) ? id : throw new FormatException("Invalid storage file ID.");

    /// <summary>Parses without I/O. Specify WithTimestamp for custom PostgreSQL schemes.</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out FileId? id, FileIdFormat format = FileIdFormat.Auto)
    {
        id = null;
        if (string.IsNullOrWhiteSpace(value) || !Enum.IsDefined(format)) return false;
        int separator = value.IndexOf(FileIdParser.SchemeSeparator, StringComparison.Ordinal);
        if (separator <= 0) return false;

        string type = value[..separator];
        if (format == FileIdFormat.Auto)
            format = type == "pg" ? FileIdFormat.WithTimestamp : FileIdFormat.WithoutTimestamp;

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
    public override string ToString() => _value;

    /// <summary>Passes the original key to string-based provider APIs.</summary>
    public static implicit operator string(FileId id) => id.ToString();
}
