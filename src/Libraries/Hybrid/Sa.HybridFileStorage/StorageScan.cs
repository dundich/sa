using Sa.HybridFileStorage.Domain;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage;

/// <summary>Provider query. Apply the literal prefix and MatchesPath before fetching metadata.
/// The shared reader applies the visible window across provider boundaries.</summary>
public sealed class StorageScan
{
    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);
    private int _skip;
    private int? _left;

    internal StorageScan(int tenantId, string prefix, FolderQuery query)
    {
        TenantId = tenantId;
        Prefix = prefix;
        Query = query;
        _skip = query.Offset;
        _left = query.Limit;
    }

    /// <summary>Required tenant.</summary>
    public int TenantId { get; }
    /// <summary>Literal file name prefix, possibly empty.</summary>
    public string Prefix { get; }
    /// <summary>Requested view and filters. Offset and limit refer to visible entries only.</summary>
    public FolderQuery Query { get; }
    /// <summary>Current fetch hint. Continue fetching until the consumer stops or candidates run out.</summary>
    public int FetchSize => Math.Min(Query.PageSize, _left ?? int.MaxValue);

    internal bool KeysOnly { get; init; }
    /// <summary>True when the scan can be satisfied with keys alone.</summary>
    public bool OmitDetails => Unfiltered && !Query.NeedsMetadata && (KeysOnly || Query.Metadata == MetadataLevel.None);
    internal bool Unfiltered { get; init; } = true;
    /// <summary>True when the provider may collapse descendants into child folders before returning candidates.</summary>
    public bool GroupFolders => Unfiltered && Query.View is FolderView.Folders or FolderView.Entries;
    internal bool Complete => _left == 0;

    /// <summary>Tests the literal prefix, depth, leaf name or child folder mask before loading metadata.</summary>
    public bool MatchesPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        int slash = path.IndexOf('/', Prefix.Length);
        bool folder = slash >= 0 && Query.View != FolderView.RecursiveFiles;
        if (folder ? Query.View == FolderView.Files : Query.View == FolderView.Folders) return false;
        var name = folder ? path.AsSpan(Prefix.Length, slash - Prefix.Length) : path.AsSpan(path.LastIndexOf('/') + 1);
        return FileSystemName.MatchesSimpleExpression(Query.Pattern, name, ignoreCase: true);
    }

    internal async IAsyncEnumerable<StorageEntry> ReadAsync(IFileStorage provider, IFileBrowser browser,
        AccessSession? access, bool keysOnly, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var file in browser.EnumerateAsync(this, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            Validate(provider, file.Id);
            if (!MatchesPath(file.Id.FileName)) continue;
            var entry = await ProjectAsync(provider, file, access, keysOnly, ct).ConfigureAwait(false);
            if (entry == null || !Query.Matches(entry)) continue;
            if (entry.Kind == StorageEntryKind.Folder && !_folders.Add(entry.Path)) continue;
            if (_skip > 0)
            {
                _skip--;
                continue;
            }
            ct.ThrowIfCancellationRequested();
            _left--;
            yield return Visible(entry);
            if (Complete) yield break;
        }
        ct.ThrowIfCancellationRequested();
    }

    private StorageEntry Visible(StorageEntry entry)
        => Query.Metadata == MetadataLevel.None && entry.Metadata != null ? entry with { Metadata = null } : entry;

    private void Validate(IFileStorage provider, FileId id)
    {
        if (id.Basket != provider.Basket || id.TenantId != TenantId || !provider.CanProcess(id.ToString())
            || !id.FileName.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Provider returned a key outside the requested scope.");
        }
        if (provider.IdFormat != (id.Timestamp.HasValue ? FileIdFormat.WithTimestamp : FileIdFormat.WithoutTimestamp))
            throw new InvalidDataException("Provider returned an unexpected key layout.");
    }

    private async ValueTask<StorageEntry?> ProjectAsync(IFileStorage provider, StorageCandidate file, AccessSession? access,
        bool keysOnly, CancellationToken ct)
    {
        string path = file.Id.FileName;
        int slash = path.IndexOf('/', Prefix.Length);
        bool folder = slash >= 0 && Query.View != FolderView.RecursiveFiles;
        if (folder && _folders.Contains(path[..slash])) return null;
        if (folder && GroupFolders && path.Length == slash + 1) return Child(path, slash);
        if (access != null) TenantPolicy.ValidateKey(file.Id);
        var rule = access?.ListingRule(file.Id, Prefix);
        if (access != null && rule == null) return null;
        bool expose = !folder && !keysOnly && CanRead(rule) && (Query.Metadata != MetadataLevel.None || Query.NeedsMetadata);
        var metadata = expose || rule?.MaxFileBytes != null
            ? await InspectAsync(provider, file, ct).ConfigureAwait(false) : null;
        if (!Fits(rule, metadata)) return null;
        if (folder) return Child(path, slash);
        return new(StorageEntryKind.File, path[(path.LastIndexOf('/') + 1)..], path, file.Id, expose ? metadata : null);
    }

    private static bool Fits(StorageAccessRule? rule, FileMetadata? metadata)
        => rule?.MaxFileBytes is not { } max || (metadata?.Length >= 0 && metadata.Length <= max);

    private static bool CanRead(StorageAccessRule? rule) => rule == null || rule.Permissions.HasFlag(StoragePermissions.Read);

    private StorageEntry Child(string path, int slash)
    {
        string child = path[..slash];
        if (FileBasket.Normalize(child) != child) throw new InvalidDataException("Invalid child folder.");
        return new(StorageEntryKind.Folder, path[Prefix.Length..slash], child, null, null);
    }

    private async ValueTask<FileMetadata?> InspectAsync(IFileStorage provider, StorageCandidate file, CancellationToken ct)
    {
        var metadata = file.Metadata;
        bool enrich = file.CanEnrich && (Query.Metadata == MetadataLevel.Extended || Query.ContentType != null);
        if ((metadata == null || enrich)
            && provider.Capabilities.HasFlag(StorageCapabilities.Metadata))
        {
            metadata = await provider.GetMetadataAsync(file.Id.ToString(), ct).ConfigureAwait(false);
        }
        if (metadata != null && (metadata.FileName != file.Id.FileName || metadata.Basket != provider.Basket || metadata.TenantId != TenantId))
            throw new InvalidDataException("Provider returned metadata outside the requested scope.");
        return metadata;
    }
}
