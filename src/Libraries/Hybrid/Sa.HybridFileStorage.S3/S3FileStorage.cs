using Sa.Classes;
using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage.S3;

internal sealed class S3FileStorage(
    IS3BucketClient client,
    S3FileStorageOptions options,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser, IFileUrlProvider, IDisposable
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
    public StorageCapabilities Capabilities => StorageCapabilities.Read | StorageCapabilities.List | StorageCapabilities.Metadata | StorageCapabilities.SignedUrl
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete);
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

    public async Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        EnsureWritable();

        if (!CanProcess(fileId))
            return false;

        var filePath = GetFilePath(fileId);
        if (!await client.IsFileExistsAsync(filePath, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await client.DeleteFileAsync(filePath, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {

        if (!CanProcess(fileId))
            return false;

        var filePath = GetFilePath(fileId);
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
        if (metadata.Mode == FileWriteMode.CreateNew)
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
        var filePath = string.Concat(_pathPrefix, "/", metadata.TenantId.ToString(System.Globalization.CultureInfo.InvariantCulture), "/", metadata.FileName);

        var extension = Path.GetExtension(filePath);
        var contentType = metadata.ContentType ?? MimeTypeMap.GetMimeType(extension);

        var id = FileId.Parse(string.Concat(_schemePrefix, filePath), FileIdFormat.WithoutTimestamp);
        await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);
        if (!await client.UploadFileAsync(filePath, contentType, fileStream, cancellationToken).ConfigureAwait(false))
            throw new IOException("S3 did not acknowledge the upload.");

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
        if (!CanProcess(fileId.ToString())) return null;
        var url = await client.GetFileUrlAsync(GetFilePath(fileId.ToString()), lifetime, cancellationToken).ConfigureAwait(false);
        return url is null ? null : new Uri(url, UriKind.Absolute);
    }

    public async Task<FileMetadata?> GetMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        if (!CanProcess(fileId)) return null;

        if (!FileIdParser.TryParse(fileId, FileIdFormat.WithoutTimestamp, out var basket, out var tenantId, out _, out var fileName))
            return null;

        var path = GetFilePath(fileId);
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

        return new FileMetadata
        {
            ContentType = headers?.ContentType,
            Length = headers?.Length,
            ETag = headers?.ETag,
            LastModifiedAt = headers?.LastModifiedAt,
            Basket = basket,
            StorageType = StorageType,
            FileName = fileName,
            TenantId = tenantId
        };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<FileId>> ListAsync(int tenantId, string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        ArgumentNullException.ThrowIfNull(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        return ListCoreAsync(tenantId, prefix, cancellationToken);
    }

    private async Task<IReadOnlyList<FileId>> ListCoreAsync(int tenantId, string prefix, CancellationToken cancellationToken)
    {
        string keyPrefix = FormattableString.Invariant($"{Basket}/{tenantId}/{prefix}");
        List<FileId> files = [];
        if (!await client.IsBucketExistsAsync(cancellationToken).ConfigureAwait(false)) return files;
        await foreach (var key in client.List(keyPrefix, cancellationToken).ConfigureAwait(false))
        {
            if (!key.EndsWith('/'))
                files.Add(FileId.Parse(_schemePrefix + key, FileIdFormat.WithoutTimestamp));
        }
        return files;
    }

    /// <inheritdoc />
    public Task<FileId?> TryResolveAsync(int tenantId, string path, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (path.Contains('\\') || path.Split('/').Any(static part => part is "" or "." or ".."))
            throw new ArgumentException("Expected a relative file path.", nameof(path));
        cancellationToken.ThrowIfCancellationRequested();
        return ResolveCoreAsync(tenantId, path, cancellationToken);
    }

    private async Task<FileId?> ResolveCoreAsync(int tenantId, string path, CancellationToken ct)
    {
        string key = FormattableString.Invariant($"{Basket}/{tenantId}/{path}");
        if (!await client.IsFileExistsAsync(key, ct).ConfigureAwait(false)) return null;
        return FileId.Parse(_schemePrefix + key, FileIdFormat.WithoutTimestamp);
    }
}
