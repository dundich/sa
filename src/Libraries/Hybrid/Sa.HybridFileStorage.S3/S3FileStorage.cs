using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage.S3;

internal sealed partial class S3FileStorage(
    IS3BucketClient client,
    S3FileStorageOptions options,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser, IFileUrlProvider, IDisposable, INativeTransfer, IRangeSource, IAccessTransfer, IConditionalSourceDelete
{
    private const string SchemeSeparator = "://";

    // The options reach this type only via Setup.AddSaS3FileStorage, whose ValidateOnStart() +
    // IValidateOptions<S3FileStorageOptions> make Basket a non-empty validated word, and the
    // pipeline only hands over a fully validated instance. The previous IsNullOrWhiteSpace
    // fallback to "share" was unreachable.
    private readonly string _pathPrefix = options.Basket;
    private readonly string _schemePrefix = $"{options.StorageType}{SchemeSeparator}";
    private readonly string _fileIdPrefix = $"{options.StorageType}{SchemeSeparator}{options.Basket}/";
    private readonly string _storageType = options.StorageType;
    private readonly bool _conditionalWrites = options.SupportsConditionalWrites && client is IS3ObjectTransfers;
    private readonly bool _conditionalDelete = options.SupportsConditionalDelete;
    private readonly bool _isReadOnly = options.IsReadOnly;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // One bucket initialization per storage, retried after a failure. A cached Task (the previous
    // design) kept a faulted result — and the first caller's cancellation token — for the lifetime
    // of the process, so a single transient S3 error or one cancelled first upload broke every
    // later upload. The gate serializes the check and is released on failure, so the next upload
    // simply tries again.
    private readonly SemaphoreSlim _bucketGate = new(1, 1);
    private volatile bool _bucketEnsured;

    public string StorageType => _storageType;
    public bool IsReadOnly => _isReadOnly;
    public StorageCapabilities Capabilities => (client is IS3ObjectTransfers ? StorageCapabilities.NativeCopy | StorageCapabilities.RangeRead : StorageCapabilities.None)
        | StorageCapabilities.Read | StorageCapabilities.List | StorageCapabilities.Metadata | StorageCapabilities.SignedUrl
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete
            | (_conditionalWrites ? StorageCapabilities.CreateNew : StorageCapabilities.None));
    public string Basket => _pathPrefix;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureWritable()
    {
        if (_isReadOnly)
            HybridFileStorageThrowHelper.ThrowWritableException();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanProcess(string? fileId)
    {
        if (string.IsNullOrEmpty(fileId)
            || !fileId.AsSpan().StartsWith(_fileIdPrefix.AsSpan(), StringComparison.Ordinal))
        {
            return false;
        }

        return FileIdParser.TryParse(
            fileId,
            FileIdFormat.WithoutTimestamp,
            out var basket,
            out _,
            out _,
            out _)
            && string.Equals(basket, _pathPrefix, StringComparison.Ordinal);
    }

    public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        EnsureWritable();

        if (!CanProcess(fileId))
            return Task.FromResult(false);

        return DeleteCoreAsync(GetFilePath(fileId), cancellationToken);
    }

    private async Task<bool> DeleteCoreAsync(string filePath, CancellationToken cancellationToken)
    {
        if (!await client.IsFileExistsAsync(filePath, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await client.DeleteFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {

        if (!CanProcess(fileId))
            return Task.FromResult(false);

        return DownloadCoreAsync(GetFilePath(fileId), loadStream, cancellationToken);
    }

    private async Task<bool> DownloadCoreAsync(string filePath, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
    {
        using var stream = await client.GetFileStreamAsync(filePath, cancellationToken).ConfigureAwait(false);
        if (stream is null || stream == Stream.Null) return false;

        await loadStream(stream, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task<StorageResult> UploadAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        EnsureWritable();
        ArgumentNullException.ThrowIfNull(fileStream);

        metadata.Validate();
        if (metadata.Mode == FileWriteMode.CreateNew && !_conditionalWrites)
            throw new NotSupportedException("This provider does not support atomic creation.");

        metadata = metadata.Prepare();

        return UploadCoreAsync(metadata, fileStream, cancellationToken);
    }

    private async Task<StorageResult> UploadCoreAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        // Оптимизированная сборка пути без лишних аллокаций
        var filePath = metadata.Address?.ToString() ?? string.Concat(_pathPrefix, "/", metadata.TenantId.ToString(System.Globalization.CultureInfo.InvariantCulture), "/", metadata.FileName);

        var contentType = metadata.ResolveContentType();

        var id = metadata.Address is { } address ? FileId.FromPath(this, address) : FileId.Parse(string.Concat(_schemePrefix, filePath), FileIdFormat.WithoutTimestamp);
        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);
        if (metadata.Mode == FileWriteMode.CreateNew)
        {
            try
            {
                await ((IS3ObjectTransfers)client).CreateNewAsync(filePath, contentType, fileStream, cancellationToken).ConfigureAwait(false);
            }
            catch (S3DestinationExistsException)
            {
                throw StorageConflict.AlreadyExists();
            }
        }
        else if (!await client.UploadFileAsync(filePath, contentType, fileStream, cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("S3 did not acknowledge the upload.");
        }

        return new StorageResult
        {
            Id = id,
            DownloadUrl = Uri.TryCreate(client.BuildFileUrl(filePath), UriKind.Absolute, out var url) ? url : null,
            UploadedAt = _timeProvider.GetUtcNow(),
        };
    }

    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        // Fast path: already ensured, skip the gate entirely.
        if (_bucketEnsured)
        {
            return;
        }

        await _bucketGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another upload may have created the bucket while this one waited.
            if (_bucketEnsured)
            {
                return;
            }

            if (!await client.IsBucketExistsAsync(cancellationToken).ConfigureAwait(false))
            {
                await client.CreateBucketAsync(cancellationToken).ConfigureAwait(false);
            }

            _bucketEnsured = true;
        }
        finally
        {
            // Released on success and on failure: a failed attempt must not poison the storage.
            _bucketGate.Release();
        }
    }

    /// <summary>
    /// No-op: the bucket-initialization gate is deliberately not disposed.
    /// </summary>
    /// <remarks>
    /// An upload may already be waiting on the gate when the container tears down; disposing it
    /// under that waiter turns an orderly shutdown into <see cref="ObjectDisposedException"/>.
    /// A <see cref="SemaphoreSlim"/> without a wait handle allocates no OS resource, so leaving it
    /// to the GC is safe. Keeping <see cref="IDisposable"/> preserves the DI lifetime contract.
    /// </remarks>
    public void Dispose()
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string GetFilePath(string fileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        ReadOnlySpan<char> span = fileId.AsSpan();
        int separatorIndex = span.IndexOf(SchemeSeparator.AsSpan());

        if (separatorIndex == -1)
            HybridFileStorageThrowHelper.ThrowInvalidFileIdFormat();

        return span[(separatorIndex + SchemeSeparator.Length)..].ToString();
    }

    public async Task<Uri?> TryGetDownloadUrlAsync(FileId fileId, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        if (fileId.Address.HasValue ? fileId.StorageType != StorageType || fileId.Basket != Basket : !CanProcess(fileId.ToString())) return null;
        var url = await client.GetFileUrlAsync(ObjectKey(fileId), lifetime, cancellationToken).ConfigureAwait(false);
        return url is null ? null : new Uri(url, UriKind.Absolute);
    }

    public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
        => CanProcess(fileId)
            ? MetadataAsync(GetFilePath(fileId), FileId.Parse(fileId, FileIdFormat.WithoutTimestamp), cancellationToken)
            : Task.FromResult<FileMetadata?>(null);

    private async Task<FileMetadata?> MetadataAsync(string path, FileId id, CancellationToken cancellationToken)
    {
        S3ObjectMetadata? headers = null;
        if (client is IS3ObjectMetadataProvider provider)
        {
            headers = await provider.HeadObjectAsync(path, cancellationToken).ConfigureAwait(false);
            if (headers is null) return null;
        }
        else if (!await client.IsFileExistsAsync(path, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new FileMetadata(id)
        {
            ContentType = headers?.ContentType,
            Length = headers?.Length,
            ETag = headers?.ETag,
            LastModifiedAt = headers?.LastModifiedAt
        };
    }

    async IAsyncEnumerable<StorageCandidate> IFileBrowser.EnumerateAsync(StorageScan scan,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        int tenantId = scan.TenantId;
        string prefix = scan.Prefix;
        string keyPrefix = FormattableString.Invariant($"{Basket}/{tenantId}/{prefix}");
        if (!await client.IsBucketExistsAsync(cancellationToken).ConfigureAwait(false)) yield break;
        if (client is IS3ObjectListing listing)
        {
            var delimiter = scan.GroupFolders || scan.Query.View == FolderView.Files ? "/" : null;
            var options = new S3ListOptions(keyPrefix, delimiter, Math.Min(scan.FetchSize, 1000));
            await foreach (var item in listing.ListEntriesAsync(options, cancellationToken).ConfigureAwait(false))
            {
                if (Candidate(scan, item) is { } file) yield return file;
            }
            yield break;
        }
        await foreach (var key in client.List(keyPrefix, cancellationToken).ConfigureAwait(false))
        {
            if (key.EndsWith('/')) continue;
            var id = FileId.Parse(_schemePrefix + key, FileIdFormat.WithoutTimestamp);
            if (scan.MatchesPath(id.FileName)) yield return new StorageCandidate(id);
        }
    }

    private StorageCandidate? Candidate(StorageScan scan, S3ListEntry item)
    {
        if (item.IsPrefix ? !scan.GroupFolders : item.Key.EndsWith('/')) return null;
        var id = FileId.Parse(_schemePrefix + item.Key, FileIdFormat.WithoutTimestamp);
        if (!scan.MatchesPath(id.FileName)) return null;
        if (scan.OmitDetails || item.Metadata is not { } info) return new StorageCandidate(id);
        if (info.Length < scan.Query.MinBytes || info.Length > scan.Query.MaxBytes) return null;
        return new StorageCandidate(id, new FileMetadata
        {
            Basket = Basket,
            TenantId = id.TenantId,
            FileName = id.FileName,
            StorageType = StorageType,
            Length = info.Length,
            LastModifiedAt = info.LastModifiedAt,
            ETag = info.ETag
        })
        {
            CanEnrich = true
        };
    }

    private IS3BucketClient Client => client;
    bool INativeTransfer.CopyOnly => true;

    private string ObjectKey(FilePath address)
        => address.BasketSpan.SequenceEqual(Basket) ? address.ToString() : throw new ArgumentException("Wrong basket.", nameof(address));

    private string ObjectKey(FileId id) => id.Address is { } address ? ObjectKey(address) : GetFilePath(id.ToString());

    Task<bool> IFileStorage.DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
        => DownloadCoreAsync(ObjectKey(address), consume, cancellationToken);

    Task<bool> IFileStorage.DeleteAsync(FilePath address, CancellationToken cancellationToken)
    {
        EnsureWritable();
        return DeleteCoreAsync(ObjectKey(address), cancellationToken);
    }

    Task<FileMetadata?> IFileStorage.GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken)
        => MetadataAsync(ObjectKey(address), FileId.FromPath(this, address), cancellationToken);

    async ValueTask<StorageCandidate?> IFileBrowser.ResolveAsync(FilePath address, bool forDelete, CancellationToken ct)
    {
        var key = ObjectKey(address);
        if (forDelete || client is not IS3ObjectMetadataProvider)
        {
            return await client.IsFileExistsAsync(key, ct).ConfigureAwait(false)
                ? new StorageCandidate(FileId.FromPath(this, address)) : null;
        }
        var id = FileId.FromPath(this, address);
        var metadata = await MetadataAsync(key, id, ct).ConfigureAwait(false);
        return metadata == null ? null : new(id, metadata);
    }

    Task IRangeSource.ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
        => ((IS3ObjectTransfers)client).ReadRangeAsync(ObjectKey(id), offset, length, consume, ct);

    async Task<StorageResult?> INativeTransfer.TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct)
    {
        if (move || client is not IS3ObjectTransfers from || destination is not S3FileStorage target
            || target.Client is not IS3ObjectTransfers to || from.Endpoint != to.Endpoint || from.Bucket != to.Bucket
            || metadata.Length == null)
        {
            return null;
        }
        string key = input.Address?.ToString() ?? FormattableString.Invariant($"{target.Basket}/{input.TenantId}/{input.FileName}");
        var id = input.Address is { } address ? FileId.FromPath(target, address) : FileId.Parse(target._schemePrefix + key, FileIdFormat.WithoutTimestamp);
        await target.EnsureBucketAsync(ct).ConfigureAwait(false);
        S3CopyConditions? conditions = input.Mode == FileWriteMode.CreateNew
            ? new(from.Bucket, true, static () => { }, null)
            : null;
        await CopyAsync(from, to, ObjectKey(source), key,
            new(metadata.Length, metadata.ContentType, metadata.ETag, metadata.LastModifiedAt), conditions, ct).ConfigureAwait(false);
        return new StorageResult
        {
            Id = id,
            UploadedAt = target._timeProvider.GetUtcNow(),
            DownloadUrl = Uri.TryCreate(to.BuildFileUrl(key), UriKind.Absolute, out var url) ? url : null
        };
    }
}
