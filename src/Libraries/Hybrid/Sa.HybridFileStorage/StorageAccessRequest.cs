namespace Sa.HybridFileStorage;

/// <summary>Effective session limits. Null means unlimited.</summary>
public sealed record StorageAccessLimits(long? MaxTotalReadBytes = null,
    int? MaxOperations = null, TimeSpan? Ttl = null);

/// <summary>One scope. An empty folder denotes the root. Extensions include their leading dot.</summary>
public sealed record StorageAccessRule(int TenantId, StoragePermissions Permissions, string? Basket,
    string Folder, IReadOnlyList<string> Extensions, long? MaxFileBytes)
{
    internal bool Allows(string path, StoragePermissions required)
    {
        if (Extensions.Count != 0 && path.Length != 0 && !path.EndsWith('/')
            && !Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }
        return (Permissions & required) == required
            || (required == StoragePermissions.Write && Permissions.HasFlag(StoragePermissions.CreateOnly));
    }
}

internal sealed record AccessPlan(StorageAccessRule[] Rules, StorageAccessLimits Limits)
{
    // A narrower scope replaces the broader one, even when its extension filter excludes the file.
    internal StorageAccessRule? Match(int tenant, string basket, string path)
    {
        StorageAccessRule? best = null;
        foreach (var rule in Rules)
        {
            if (rule.TenantId != tenant || (rule.Basket != null && rule.Basket != basket)
                || !path.StartsWith(rule.Folder, StringComparison.Ordinal))
            {
                continue;
            }
            if (best?.Basket is null || rule.Folder.Length > best.Folder.Length) best = rule;
        }
        return best;
    }
}

/// <summary>Builds a request. The factory snapshots all rules before the first policy check.</summary>
public sealed class StorageAccessRequest
{
    private const StoragePermissions Allowed = StoragePermissions.ReadOnly | StoragePermissions.Write
        | StoragePermissions.Delete | StoragePermissions.CreateOnly;
    private readonly List<StorageAccessRule> _rules = [];
    private StorageAccessLimits _limits = new();

    /// <summary>Adds a unique scope. Folder grants cover descendants. The most specific scope wins.</summary>
    public StorageAccessRequest ForTenant(int tenantId, StoragePermissions permissions, string? basket = null,
        string? folder = null, IEnumerable<string>? extensions = null, long? maxFileBytes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        if (permissions == StoragePermissions.None || (permissions & ~Allowed) != 0
            || permissions.HasFlag(StoragePermissions.Write | StoragePermissions.CreateOnly))
        {
            throw new ArgumentOutOfRangeException(nameof(permissions));
        }
        if (basket != null) StorageNaming.ValidateBasket(basket, nameof(basket));
        if (folder != null && basket == null) throw new ArgumentException("Specify a basket for a folder.", nameof(basket));
        string prefix = folder is null ? "" : FileBasket.Normalize(folder.TrimEnd('/', '\\')) + "/";
        if (maxFileBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        var rule = new StorageAccessRule(tenantId, permissions, basket, prefix, Freeze(extensions), maxFileBytes);
        lock (_rules)
        {
            if (_rules.Exists(r => r.TenantId == tenantId && r.Basket == basket && r.Folder == prefix))
                throw new ArgumentException("Specify each scope once.", nameof(tenantId));
            _rules.Add(rule);
        }
        return this;
    }

    private static IReadOnlyList<string> Freeze(IEnumerable<string>? extensions)
    {
        if (extensions is null) return Array.Empty<string>();
        var values = extensions.ToArray();
        if (values.Length == 0 || values.Any(static e => string.IsNullOrWhiteSpace(e) || e[0] != '.'
            || e.Length < 2 || e.AsSpan(1).ContainsAny('.', '/', '\\') || e.Trim() != e))
        {
            throw new ArgumentException("Expected extensions such as .pdf.", nameof(extensions));
        }
        return Array.AsReadOnly(values);
    }

    /// <summary>Sets session read budgets in bytes and the number of logical operations.</summary>
    public StorageAccessRequest WithLimits(long? maxTotalReadBytes = null, int? maxOperations = null)
    {
        if (maxTotalReadBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxTotalReadBytes));
        if (maxOperations < 0) throw new ArgumentOutOfRangeException(nameof(maxOperations));
        lock (_rules) _limits = new(maxTotalReadBytes, maxOperations, _limits.Ttl);
        return this;
    }

    /// <summary>Requests a local time limit, capped by the optional registration lifetime.</summary>
    public StorageAccessRequest WithTtl(TimeSpan ttl)
    {
        if (ttl < TimeSpan.FromMilliseconds(1) || ttl > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(ttl));
        lock (_rules) _limits = _limits with { Ttl = ttl };
        return this;
    }

    internal AccessPlan Snapshot(TimeSpan? ceiling)
    {
        lock (_rules)
        {
            if (_rules.Count == 0) throw new InvalidOperationException("Request at least one tenant.");
            var limits = _limits.Ttl == null || _limits.Ttl > ceiling ? _limits with { Ttl = ceiling } : _limits;
            return new([.. _rules], limits);
        }
    }
}
