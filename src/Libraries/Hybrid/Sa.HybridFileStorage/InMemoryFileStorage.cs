using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;

namespace Sa.HybridFileStorage;

/// <summary>
/// An in-memory implementation of <see cref="IFileStorage"/> that stores file data as byte arrays in a <c>ConcurrentDictionary</c>.
/// Suitable for testing, caching, or small-scale scenarios where persistence is not required.
/// </summary>
public sealed class InMemoryFileStorage(
    InMemoryFileStorageOptions? options = null,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser, IStorageCounter, INativeTransfer, IRangeSource
{
    private readonly InMemoryFileStorageOptions _options = options ?? new();

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Gets the default storage type identifier for in-memory storage.
    /// </summary>
    public const string DefaultStorageType = "mem";

    private sealed class Entry(FileId id, byte[] data, string? contentType, DateTimeOffset created, DateTimeOffset modified)
    {
        internal FileId Id { get; } = id;
        internal byte[] Data { get; } = data;
        internal string? ContentType { get; } = contentType;
        internal DateTimeOffset Created { get; } = created;
        internal DateTimeOffset Modified { get; } = modified;

        // A stream never moves to another entry, even when a native copy shares the byte array.
        private MemoryReadStream? _idle;

        internal async Task<bool> ReadAsync(Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var stream = Interlocked.Exchange(ref _idle, null) ?? new MemoryReadStream();
            stream.Open(Data);
            try
            {
                await consume(stream, ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                // Even if the consumer closes the stream early, only its completion ends the loan.
                stream.Dispose();
                Interlocked.CompareExchange(ref _idle, stream, null);
            }
        }
    }

    private readonly ConcurrentDictionary<string, Entry> _storage = [];
    // Snapshot only the ordered keys. A slow enumerator must not retain deleted payloads.
    private volatile ImmutableSortedSet<string> _keys = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);

    // Guards the read-check-write sequence of an upload and the remove-and-subtract of a delete,
    // so the dictionary and _totalSizeBytes always agree. Reads (download, metadata) stay lock-free.
    private readonly Lock _gate = new();

    private long _totalSizeBytes;

    /// <summary>
    /// Gets the basket (container) name used by this storage instance.
    /// </summary>
    public string Basket => _options.Basket;

    /// <summary>
    /// Gets the storage type identifier (<c>"mem"</c>).
    /// </summary>
    public string StorageType => DefaultStorageType;

    /// <summary>
    /// Gets a value indicating whether this storage instance is read-only.
    /// </summary>
    public bool IsReadOnly => _options.IsReadOnly;

    /// <inheritdoc />
    public StorageCapabilities Capabilities => StorageCapabilities.NativeCopy | StorageCapabilities.RangeRead | StorageCapabilities.Read | StorageCapabilities.List | StorageCapabilities.Metadata
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete | StorageCapabilities.CreateNew);

    /// <summary>
    /// Gets the scheme separator used to construct file IDs in the format <c>"storageType://basket/tenant/filename"</c>.
    /// </summary>
    public const string SchemeSeparator = "://";

    // The scheme prefix, separator included: a bare StartsWith("mem") would also claim ids of an
    // unrelated scheme such as "memory://" (or a name like "member.txt").
    private static readonly string SchemePrefix = $"{DefaultStorageType}{SchemeSeparator}";

    private void EnsureWritable()
    {
        if (IsReadOnly)
        {
            throw new HybridFileStorageWritableException();
        }
    }

    /// <summary>Stores a copy of the stream under a new file id.</summary>
    /// <param name="metadata">The upload metadata.</param>
    /// <param name="fileStream">The content to store.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The stored file identity.</returns>
    public Task<StorageResult> UploadAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(fileStream);
        EnsureWritable();

        metadata.Validate();

        return UploadCoreAsync(metadata.Prepare(), fileStream, cancellationToken);
    }

    private async Task<StorageResult> UploadCoreAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        using var memoryStream = new MemoryStream();
        await fileStream.CopyToAsync(memoryStream, cancellationToken)
            .ConfigureAwait(false);
        byte[] fileData = memoryStream.ToArray();

        return Store(metadata, fileData);
    }

    Task IRangeSource.ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_storage.TryGetValue(id.ToString(), out var entry)) throw new FileNotFoundException();
        int start = (int)Math.Min(offset, entry.Data.Length);
        int size = (int)Math.Min(length, entry.Data.Length - start);
        return ReadSliceAsync(entry.Data, start, size, consume, ct);
    }

    private static async Task ReadSliceAsync(byte[] bytes, int start, int size, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        using var buffer = new MemoryStream(bytes, start, size, false);
        await consume(buffer, bytes.Length, ct).ConfigureAwait(false);
    }

    bool INativeTransfer.AtomicMove => true;

    private static long LastOrder;
    private readonly long _lockOrder = Interlocked.Increment(ref LastOrder);

    Task<StorageResult?> INativeTransfer.TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct)
    {
        if (destination is not InMemoryFileStorage target) return Task.FromResult<StorageResult?>(null);
        // Consistent ordering allows unrelated baskets to transfer in parallel.
        var first = _lockOrder < target._lockOrder ? _gate : target._gate;
        var second = _lockOrder < target._lockOrder ? target._gate : _gate;
        lock (first)
            lock (second)
            {
                ct.ThrowIfCancellationRequested();
                if (!_storage.TryGetValue(source.ToString(), out var entry)) throw new FileNotFoundException();
                long credit = move && ReferenceEquals(this, target) ? entry.Data.LongLength : 0;
                var committed = target.Store(input with { ContentType = entry.ContentType }, entry.Data, credit);
                if (move)
                {
                    _storage.TryRemove(source.ToString(), out _);
                    _keys = _keys.Remove(source.ToString());
                    _totalSizeBytes -= entry.Data.Length;
                }
                return Task.FromResult<StorageResult?>(committed);
            }
    }

    private StorageResult Store(UploadFileInput metadata, byte[] fileData, long credit = 0)
    {
        var id = metadata.Address is { } address
            ? FileId.FromPath(this, address)
            : FileId.Parse(SchemePrefix + Path.Combine(Basket, metadata.TenantId.ToString(CultureInfo.InvariantCulture),
                metadata.FileName).Replace('\\', '/'), FileIdFormat.WithoutTimestamp);
        string fileId = id.ToString();
        DateTimeOffset now;
        // Check the size limit and insert under one gate. A re-upload replaces the payload under
        // the same file ID, so only the delta is charged: charging the full length again would
        // make repeated uploads of one file trip the limit while a single file's worth of data is
        // held. The gate makes the read-check-write sequence atomic, so two concurrent uploads of
        // one file ID cannot both charge the full payload, and a concurrent delete cannot subtract
        // a size this upload has already accounted for.
        lock (_gate)
        {
            now = _timeProvider.GetUtcNow();
            var created = now;
            long delta = fileData.Length;

            if (_storage.TryGetValue(fileId, out var previous))
            {
                if (metadata.Mode == FileWriteMode.CreateNew)
                    throw StorageConflict.AlreadyExists();

                created = previous.Created;
                delta -= previous.Data.LongLength;
            }

            long newSize = _totalSizeBytes + delta;

            if (delta > 0 && _options.MaxSizeBytes > 0 && newSize - credit > _options.MaxSizeBytes)
            {
                throw new InvalidOperationException(
                    $"In-memory storage size limit ({_options.MaxSizeBytes} bytes) exceeded.");
            }

            _storage[fileId] = new(id, fileData, metadata.ContentType, created, now);
            _keys = _keys.Add(fileId);
            _totalSizeBytes = newSize;
        }

        return new StorageResult
        {
            Id = id,
            UploadedAt = now,
        };
    }

    /// <inheritdoc />
    public Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {
        // Validation stays on the non-async path so a bad argument reaches the caller as a
        // synchronous throw instead of being captured in the returned task.
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(loadStream);

        if (!CanProcess(fileId))
            return Task.FromResult(false);

        return _storage.TryGetValue(fileId, out var entry)
            ? entry.ReadAsync(loadStream, cancellationToken) : Task.FromResult(false);
    }

    // Upload and resolution already have the dictionary key. A freshly bound FileId
    // can still use the span lookup without formatting a string just for this read.
    private Entry? Find(FileId id, CancellationToken ct)
        => id.FormattedKey is { } key ? _storage.GetValueOrDefault(key) : Find(id.Address!.Value, ct);

    internal Task<bool> ReadAsync(FileId id, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
        => Find(id, ct)?.ReadAsync(consume, ct) ?? Task.FromResult(false);

    // The stored array is immutable for the lifetime of a read, even after overwrite or deletion.
    // Only the BCL destinations selected by the facade can receive it directly.
    internal async Task<bool> CopyToAsync(FileId id, Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var entry = Find(id, ct);
        if (entry == null) return false;
        ct.ThrowIfCancellationRequested();
        if (entry.Data.Length > 0) await destination.WriteAsync(entry.Data.AsMemory(), ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        EnsureWritable();


        if (!CanProcess(fileId))
            return Task.FromResult(false);

        // Same gate as the upload: removing the payload and subtracting its size must be one step,
        // and it must not interleave with a re-upload of the same ID.
        lock (_gate)
        {
            if (_storage.TryRemove(fileId, out var fileData))
            {
                _keys = _keys.Remove(fileId);
                _totalSizeBytes -= fileData.Data.Length;
                return Task.FromResult(true);
            }
        }

        return Task.FromResult(false);
    }

    /// <inheritdoc />
    public bool CanProcess(string? fileId)
        => !string.IsNullOrEmpty(fileId)
            && fileId.AsSpan().StartsWith(SchemePrefix.AsSpan(), StringComparison.Ordinal);

    /// <inheritdoc />
    public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileId);

        if (!CanProcess(fileId) || !_storage.TryGetValue(fileId, out var bytes))
            return Task.FromResult<FileMetadata?>(null);

        return Task.FromResult<FileMetadata?>(Describe(bytes.Id, bytes));
    }

    private static FileMetadata Describe(FileId id, Entry bytes)
        => new(id)
        {
            Length = bytes.Data.LongLength,
            ContentType = bytes.ContentType,
            CreatedAt = bytes.Created,
            LastModifiedAt = bytes.Modified
        };

    private Entry? Find(FilePath address, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (address.Origin.IsDefault || !address.BasketSpan.SequenceEqual(Basket))
            throw new ArgumentException("Expected a path in this basket.", nameof(address));
        int length = checked(SchemePrefix.Length + Basket.Length + 12 + address.PathSpan.Length);
        char[]? rented = length <= 512 ? null : ArrayPool<char>.Shared.Rent(length);
        Span<char> buffer = rented is null ? stackalloc char[length] : rented;
        try
        {
            address.WriteProviderKey(buffer, StorageType, out int written);
            return _storage.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(buffer[..written], out var entry) ? entry : null;
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <inheritdoc />
    public Task<FileId?> TryResolveAsync(int tenantId, string path, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        string scope = Basket.Length == 0 ? "" : Basket + "/";
        string key = FormattableString.Invariant($"{SchemePrefix}{scope}{tenantId}/{path}");
        return Task.FromResult(_storage.TryGetValue(key, out var entry) ? entry.Id : null);
    }

    ValueTask<StorageCandidate?> IFileBrowser.ResolveAsync(FilePath address, bool forDelete, CancellationToken cancellationToken)
        => new(Find(address, cancellationToken) is { } entry ? new StorageCandidate(entry.Id) : null);

    Task<bool> IFileStorage.DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
        => Find(address, cancellationToken) is { } entry
            ? entry.ReadAsync(consume, cancellationToken) : Task.FromResult(false);

    Task<bool> IFileStorage.DeleteAsync(FilePath address, CancellationToken cancellationToken)
    {
        EnsureWritable();
        return Find(address, cancellationToken) is { } entry
            ? DeleteAsync(entry.Id.ToString(), cancellationToken) : Task.FromResult(false);
    }

    Task<FileMetadata?> IFileStorage.GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken)
        => Task.FromResult(Find(address, cancellationToken) is { } entry ? Describe(entry.Id, entry) : null);

    IAsyncEnumerable<StorageCandidate> IFileBrowser.EnumerateAsync(StorageScan scan, CancellationToken ct)
        => MatchingFiles(scan, ct).ToAsyncEnumerable();

    private string KeyPrefix(StorageScan scan)
    {
        string scope = Basket.Length == 0 ? "" : Basket + "/";
        return FormattableString.Invariant($"{SchemePrefix}{scope}{scan.TenantId}/{scan.Prefix}");
    }

    private static int LowerBound(ImmutableSortedSet<string> keys, string prefix)
    {
        int index = keys.IndexOf(prefix);
        return index < 0 ? ~index : index;
    }

    ValueTask<int?> IStorageCounter.CountAsync(StorageScan scan, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (scan.Query is not { View: FolderView.RecursiveFiles, Pattern: "*", NeedsMetadata: false })
            return ValueTask.FromResult<int?>(null);
        var keys = _keys;
        string prefix = KeyPrefix(scan);
        return ValueTask.FromResult<int?>(LowerBound(keys, prefix[..^1] + "0") - LowerBound(keys, prefix));
    }

    private IEnumerable<StorageCandidate> MatchingFiles(StorageScan scan, CancellationToken ct)
    {
        string prefix = KeyPrefix(scan);
        var cursor = new KeyCursor(prefix);
        while (cursor.Next(_keys) is { } key)
        {
            ct.ThrowIfCancellationRequested();
            var id = FileId.Parse(key, FileIdFormat.WithoutTimestamp);
            if (!scan.MatchesPath(id.FileName) || !_storage.TryGetValue(key, out var entry)) continue;
            if (entry.Data.LongLength < scan.Query.MinBytes || entry.Data.LongLength > scan.Query.MaxBytes) continue;
            yield return new StorageCandidate(id, scan.OmitDetails ? null : Describe(id, entry));
        }
    }

    // Only the last key is pinned while a page is parked. Re-seek after a mutation.
    private sealed class KeyCursor(string prefix)
    {
        private WeakReference<ImmutableSortedSet<string>>? _snapshot;
        private string? _after;
        private int _index;

        internal string? Next(ImmutableSortedSet<string> keys)
        {
            if (_snapshot == null || _after is null)
            {
                _index = LowerBound(keys, prefix);
                _snapshot = new(keys);
            }
            else if (!_snapshot.TryGetTarget(out var prior) || prior != keys)
            {
                int position = keys.IndexOf(_after);
                _index = position < 0 ? ~position : position + 1;
                _snapshot.SetTarget(keys);
            }
            if (_index >= keys.Count) return null;
            _after = keys[_index++];
            return _after.StartsWith(prefix, StringComparison.Ordinal) ? _after : null;
        }
    }
}
