using Sa.Data.TempFolder;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorage.FileSystem;

/// <summary>
/// fs://share/tenant/filename
/// </summary>
/// <remarks>
/// Content reads, writes and deletes use the configured temp folder. Listing and stat use
/// PathGuard and filesystem attributes without opening the content stream.
/// </remarks>
internal sealed class FileSystemStorage(
    ITempFolder tempFolder,
    FileSystemStorageOptions options,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser, INativeTransfer, IRangeSource, IAccessTransfer
{
    private const string SchemeSeparator = "://";

    // NTFS is case-insensitive by default, so a resolved path that differs from the configured
    // root only in casing is still inside it. Same rule as PathGuard in Sa.Data.TempFolder.
    private static readonly StringComparison s_pathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // The temp folder hands out a fully qualified root; the trim keeps the prefix comparisons
    // below free of a trailing separator.
    private readonly string _root = Path.TrimEndingDirectorySeparator(tempFolder.RootPath);

    private readonly string _basePathScope = Path.TrimEndingDirectorySeparator(
        Path.Combine(tempFolder.RootPath, options.Basket));

    private readonly string _schemePrefix = $"{options.StorageType}{SchemeSeparator}";
    private readonly string _storageType = options.StorageType;
    private readonly bool _isReadOnly = options.IsReadOnly;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string Basket => options.Basket;
    public string StorageType => _storageType;
    public StorageCapabilities Capabilities => StorageCapabilities.NativeCopy | StorageCapabilities.RangeRead | StorageCapabilities.Read | StorageCapabilities.List | StorageCapabilities.Metadata
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete
            | (tempFolder is ITempFolderTransfers ? StorageCapabilities.CreateNew : StorageCapabilities.None));

    public bool IsReadOnly => _isReadOnly;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureWritable()
    {
        if (_isReadOnly)
            HybridFileStorageThrowHelper.ThrowWritableException();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanProcess(string? fileId)
    {
        if (string.IsNullOrEmpty(fileId)) return false;

        if (!fileId.AsSpan().StartsWith(_schemePrefix.AsSpan(), StringComparison.Ordinal))
            return false;

        return IsFileIdWithinBase(fileId);
    }

    // A partially copied sibling must never be addressable by a tenant, even through a raw ID.
    private static bool IsStaging(string path)
    {
        var name = Path.GetFileName(path.AsSpan());
        return name.Length == 40 && name.StartsWith(".sa-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name[4..^4], "N", out _);
    }

    private static void CheckName(string name)
    {
        if (IsStaging(name)) throw new ArgumentException("Reserved staging file name.", nameof(name));
    }

    async Task IRangeSource.ReadRangeAsync(FileId id, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        if (id.Address is null && (!CanProcess(id.ToString()) || !NamesAFile(id.ToString()))) throw new FileNotFoundException();
        string key = SourcePath(id);
        if (IsStaging(key)) throw new FileNotFoundException();
        bool found = await tempFolder.ReadAsync(key, async (stream, token) =>
        {
            long size = stream.Length;
            stream.Position = Math.Min(offset, size);
            using var slice = ProviderStreams.LimitRead(stream, Math.Min(size - stream.Position, length), token);
            await consume(slice, size, token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        if (!found) throw new FileNotFoundException();
    }

    private string SourcePath(FileId id) => id.Address is { } address ? CanonicalKey(address) : FileIdToPath(id.ToString());

    private ITempFolder Folder => tempFolder;

    async Task<StorageResult?> INativeTransfer.TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
        FileMetadata metadata, bool move, CancellationToken ct)
    {
        if (destination is not FileSystemStorage target || input.Mode != FileWriteMode.Overwrite
            || tempFolder is not ITempFolderTransfers folder || !ReferenceEquals(tempFolder, target.Folder)
            || !folder.CanTransferTo(target.Folder))
        {
            return null;
        }
        string original = SourcePath(source);
        if (IsStaging(original)) throw new FileNotFoundException();
        var (relative, id) = target.Destination(input);
        var transfer = new FileTransferOptions { Mode = move ? FileTransferMode.Move : FileTransferMode.Copy };
        var (_, path) = await folder.TransferAsync(original, target.Folder, relative, transfer, ct).ConfigureAwait(false);
        return new StorageResult { Id = id, LocalPath = path, UploadedAt = target._timeProvider.GetUtcNow() };
    }

    bool IAccessTransfer.SupportsRoute(IFileStorage destination)
        => tempFolder is ITempFolderTransfers folder && destination is FileSystemStorage target && folder.CanTransferTo(target.Folder);

    async Task<StorageResult?> IAccessTransfer.TryTransferAsync(FileId source, IFileStorage destination,
        UploadFileInput input, FileMetadata expected, TransferGuard guard, CancellationToken ct)
    {
        var target = (FileSystemStorage)destination;
        target.EnsureWritable();
        if (guard.Move) EnsureWritable();
        string original = SourcePath(source);
        if (IsStaging(original)) throw new FileNotFoundException();
        var (relative, id) = target.Destination(input, strict: true);
        var transfer = new FileTransferOptions
        {
            ExpectedSource = new FileStamp(expected.Length ?? throw new IOException("Missing file length."),
                expected.LastModifiedAt ?? throw new IOException("Missing timestamp.")),
            Mode = guard.Move ? FileTransferMode.Move : FileTransferMode.Copy,
            WriteMode = input.Mode == FileWriteMode.CreateNew ? FileTransferWriteMode.CreateNew : FileTransferWriteMode.Default,
            CheckAccess = guard.Check
        };
        try
        {
            await ((ITempFolderTransfers)tempFolder).TransferAsync(original, target.Folder, relative, transfer, ct).ConfigureAwait(false);
        }
        catch (DestinationExistsException)
        {
            throw StorageConflict.AlreadyExists();
        }
        return new StorageResult { Id = id, UploadedAt = target._timeProvider.GetUtcNow() };
    }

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
        if (metadata.Mode == FileWriteMode.CreateNew && tempFolder is not ITempFolderTransfers)
            throw new NotSupportedException("This provider does not support atomic creation.");

        metadata = metadata.Prepare();

        return UploadCoreAsync(metadata, fileStream, cancellationToken);
    }

    private async Task<StorageResult> UploadCoreAsync(
        UploadFileInput metadata,
        Stream fileStream,
        CancellationToken cancellationToken)
    {
        var (relativePath, id) = Destination(metadata);
        string absolutePath;
        try
        {
            (_, absolutePath) = metadata.Mode == FileWriteMode.CreateNew
                ? await ((ITempFolderTransfers)tempFolder).CreateNewAsync(fileStream, relativePath, cancellationToken).ConfigureAwait(false)
                : await tempFolder.WriteAsync(fileStream, relativePath, cancellationToken).ConfigureAwait(false);
        }
        catch (DestinationExistsException)
        {
            throw StorageConflict.AlreadyExists();
        }

        return new StorageResult
        {
            Id = id,
            LocalPath = absolutePath,
            UploadedAt = _timeProvider.GetUtcNow(),
        };
    }

    public Task<bool> DownloadAsync(
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        ArgumentNullException.ThrowIfNull(loadStream);

        if (!CanProcess(fileId) || !NamesAFile(fileId))
            return Task.FromResult(false);

        // The temp folder already reads a missing file as `false` and rejects a directory path;
        // a non-existent file therefore keeps the provider's historical "return false" contract.
        return tempFolder.ReadAsync(FileIdToPath(fileId), loadStream, cancellationToken);
    }

    public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileId);
        EnsureWritable();

        if (!CanProcess(fileId) || !NamesAFile(fileId))
            return Task.FromResult(false);

        return tempFolder.DeleteFileAsync(FileIdToPath(fileId), cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string FileIdToPath(string fileId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        ReadOnlySpan<char> span = fileId.AsSpan();
        int separatorIndex = span.IndexOf(SchemeSeparator.AsSpan());

        if (separatorIndex == -1)
            HybridFileStorageThrowHelper.ThrowInvalidFileIdFormat();

        return span[(separatorIndex + SchemeSeparator.Length)..].ToString();
    }

    /// <summary>
    /// Whether <paramref name="fileId"/> names an actual file of this storage's layout — a tenant
    /// and a non-empty file name after the basket.
    /// </summary>
    /// <remarks>
    /// <see cref="CanProcess"/> answers <i>ownership</i>: an ID truncated to the basket
    /// (<c>fs://share</c>) or to a tenant directory (<c>fs://share/1</c>) resolves inside the scope
    /// and is therefore this storage's. It names no file, though, and the temp folder rejects a
    /// directory path with <see cref="InvalidOperationException"/> — while "there is no file" is the
    /// contract here. The same parser the metadata path uses decides, so download, delete and
    /// metadata agree on what a file ID is.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool NamesAFile(string fileId)
        => !IsStaging(fileId) && FileIdParser.TryParse(
            fileId, FileIdFormat.WithoutTimestamp,
            out _, out _, out _, out _);

    /// <summary>
    /// Determines whether <paramref name="fileId"/> resolves to a file inside this storage's basket.
    /// </summary>
    /// <remarks>
    /// One resolve per call: the root is fully qualified, so <see cref="Path.Combine(string, string)"/>
    /// already yields an absolute path and <see cref="Path.GetFullPath(string)"/> is only there to
    /// normalise <c>..</c> and redundant separators before the containment check. <c>CanProcess</c>
    /// runs for every storage in a hybrid chain, so a second resolve would be pure overhead.
    /// </remarks>
    private bool IsFileIdWithinBase(string fileId)
    {
        string full;
        try
        {
            full = Path.GetFullPath(Path.Combine(_root, FileIdToPath(fileId)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A file ID is caller input and CanProcess is a predicate: an ID the OS cannot resolve
            // (a NUL character, an unsupported form, an over-long path) is "not mine", not an
            // error. The hybrid chain probes every storage with this before any failover handling,
            // so throwing here would abort the operation instead of letting the next candidate vote.
            return false;
        }

        var scope = _basePathScope.AsSpan();
        if (!full.AsSpan().StartsWith(scope, s_pathComparison))
            return false;

        // A trailing separator — or the end of the path — must follow the base scope; without it
        // a sibling basket that merely shares the prefix (`share` vs `share2`) would be claimed.
        return full.Length == scope.Length
            || full[scope.Length] == Path.DirectorySeparatorChar
            || full[scope.Length] == Path.AltDirectorySeparatorChar;
    }

    public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanProcess(fileId) || IsStaging(fileId) || !FileId.TryParse(fileId, out var id, FileIdFormat.WithoutTimestamp))
        {
            return Task.FromResult<FileMetadata?>(null);
        }
        string full = Guard(FileIdToPath(fileId));
        return Task.FromResult(Describe(new FileInfo(full), id));
    }

    private string Guard(string path)
    {
        string full = PathGuard.Resolve(_root, path);
        PathGuard.AssertNoSymlinkComponents(_root, full);
        return full;
    }

    private static FileMetadata? Describe(FileInfo file, FileId id)
    {
        file.Refresh();
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        return new FileMetadata(id)
        {
            Length = file.Length,
            CreatedAt = file.CreationTimeUtc,
            LastModifiedAt = file.LastWriteTimeUtc
        };
    }

    IAsyncEnumerable<StorageCandidate> IFileBrowser.EnumerateAsync(StorageScan scan, CancellationToken cancellationToken)
        => Walk(scan, cancellationToken).ToAsyncEnumerable();

    private IEnumerable<StorageCandidate> Walk(StorageScan scan, CancellationToken ct)
    {
        string relative = FormattableString.Invariant($"{Basket}/{scan.TenantId}/{scan.Prefix}");
        var directory = new DirectoryInfo(Guard(relative));
        if (!directory.Exists) yield break;
        var settings = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            RecurseSubdirectories = !scan.GroupFolders && scan.Query.View != FolderView.Files
        };
        foreach (var entry in directory.EnumerateFileSystemInfos("*", settings))
        {
            ct.ThrowIfCancellationRequested();
            if (Candidate(scan, entry) is { } candidate) yield return candidate;
        }
    }

    private StorageCandidate? Candidate(StorageScan scan, FileSystemInfo entry)
    {
        if (entry is DirectoryInfo && !scan.GroupFolders || IsStaging(entry.Name)) return null;
        string key = Path.GetRelativePath(_root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
        if (entry is DirectoryInfo) key += "/";
        var id = FileId.Parse(_schemePrefix + key, FileIdFormat.WithoutTimestamp);
        if (!scan.MatchesPath(id.FileName)) return null;
        Guard(key);
        if (scan.OmitDetails || entry is not FileInfo file) return new StorageCandidate(id);
        var info = Describe(file, id);
        if (info == null || info.Length < scan.Query.MinBytes || info.Length > scan.Query.MaxBytes) return null;
        return new StorageCandidate(id, info);
    }

    private (string Path, FileId Id) Destination(UploadFileInput input, bool strict = false)
    {
        if (input.Address is { } address)
        {
            string key = CanonicalKey(address);
            CheckName(key);
            return (key, FileId.FromPath(this, address));
        }
        string name = PathSanitizer.SanitizeRelativePath(input.FileName).Replace(Path.DirectorySeparatorChar, '/');
        if (strict && name != input.FileName) throw new UnauthorizedAccessException("Destination requires path rewriting.");
        CheckName(name);
        string relative = FormattableString.Invariant($"{Basket}/{input.TenantId}/{name}");
        return (relative, FileId.Parse(_schemePrefix + relative, FileIdFormat.WithoutTimestamp));
    }

    private string CanonicalKey(FilePath address)
    {
        if (!address.BasketSpan.SequenceEqual(Basket)) throw new ArgumentException("Wrong basket.", nameof(address));
        var path = address.PathSpan;
        foreach (var range in path.Split('/')) PathSanitizer.EnsurePortableName(path[range]);
        return address.ToString();
    }

    ValueTask<StorageCandidate?> IFileBrowser.ResolveAsync(FilePath address, bool forDelete, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string key = CanonicalKey(address);
        if (IsStaging(key)) return default;
        var file = new FileInfo(Guard(key));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return default;
        return new(new StorageCandidate(FileId.FromPath(this, address)));
    }

    Task<bool> IFileStorage.DownloadAsync(FilePath address, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
    {
        string key = CanonicalKey(address);
        return IsStaging(key) ? Task.FromResult(false) : tempFolder.ReadAsync(key, consume, cancellationToken);
    }

    Task<bool> IFileStorage.DeleteAsync(FilePath address, CancellationToken cancellationToken)
    {
        EnsureWritable();
        string key = CanonicalKey(address);
        return IsStaging(key) ? Task.FromResult(false) : tempFolder.DeleteFileAsync(key, cancellationToken);
    }

    Task<FileMetadata?> IFileStorage.GetPathMetadataAsync(FilePath address, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string key = CanonicalKey(address);
        return Task.FromResult(IsStaging(key) ? null : Describe(new FileInfo(Guard(key)), FileId.FromPath(this, address)));
    }
}
