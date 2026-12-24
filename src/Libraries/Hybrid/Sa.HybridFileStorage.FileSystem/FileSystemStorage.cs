using Sa.Data.TempFolder;
using Sa.HybridFileStorage.Domain;
using System.Runtime.CompilerServices;


namespace Sa.HybridFileStorage.FileSystem;

/// <summary>
/// fs://share/tenant/filename
/// </summary>
/// <remarks>
/// All file I/O — writing, reading and deleting — is delegated to the keyed
/// <see cref="ITempFolder"/> this storage was registered with (see
/// <see cref="Setup.AddSaFileSystemFileStorage"/>), so the storage no longer opens
/// <c>FileStream</c>s or calls <c>File.Delete</c> itself: path guarding, cleanup activity and
/// retries belong to the temp folder, and this type only maps a file ID to a relative path and
/// shapes the result.
/// </remarks>
internal sealed class FileSystemStorage(
    ITempFolder tempFolder,
    FileSystemStorageOptions options,
    TimeProvider? timeProvider = null) : IFileStorage, IFileBrowser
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
    public StorageCapabilities Capabilities => StorageCapabilities.Read | StorageCapabilities.List | StorageCapabilities.Metadata
        | (IsReadOnly ? StorageCapabilities.None : StorageCapabilities.Write | StorageCapabilities.Delete);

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
        string filename = PathSanitizer.SanitizeRelativePath(metadata.FileName);

        // The layout and the file ID stay exactly as before: {Basket}/{tenant}/{file}, joined
        // with forward slashes. The sanitizer emits the platform separator for nested names, so it
        // is converted here — a file ID is a cross-platform identifier (`fs://share/1/sub/file.txt`
        // on every OS), and the temp folder accepts '/' on every platform. The temp folder
        // resolves and guards the path against its root.
        string relativePath = string.Concat(
            Basket,
            "/",
            metadata.TenantId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/",
            filename.Replace(Path.DirectorySeparatorChar, '/'));

        var id = FileId.Parse(string.Concat(_schemePrefix, relativePath), FileIdFormat.WithoutTimestamp);
        var (_, absolutePath) = await tempFolder
            .WriteAsync(fileStream, relativePath, cancellationToken)
            .ConfigureAwait(false);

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
        => FileIdParser.TryParse(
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

    public async Task<FileMetadata?> GetMetadataAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        if (!CanProcess(fileId))
            return null;

        if (!FileIdParser.TryParse(fileId, FileIdFormat.WithoutTimestamp, out _, out var tenantId, out _, out var fileName))
            return null;

        long? length = null;
        DateTimeOffset? created = null;
        DateTimeOffset? modified = null;
        bool found = await DownloadAsync(fileId, (stream, _) =>
        {
            length = stream.CanSeek ? stream.Length : null;
            if (stream is FileStream file)
            {
                created = File.GetCreationTimeUtc(file.SafeFileHandle);
                modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
            }
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);

        if (!found) return null;

        return new FileMetadata
        {
            StorageType = StorageType,
            Length = length,
            CreatedAt = created,
            LastModifiedAt = modified,
            // The configured basket, not the one spelled in the file ID: an ID only reaches this
            // point when CanProcess mapped it inside {RootPath}/{Basket}, and reporting the
            // configured value keeps the metadata consistent with Basket even for the odd IDs the
            // parser legitimately accepts (the Postgres provider does the same).
            Basket = Basket,
            FileName = fileName,
            TenantId = tenantId
        };
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<FileId>> ListAsync(int tenantId, string prefix, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tenantId);
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Contains('\\') || prefix.Split('/').Any(static part => part is "." or ".."))
            throw new ArgumentException("Invalid path prefix.", nameof(prefix));
        cancellationToken.ThrowIfCancellationRequested();
        return ListCoreAsync(tenantId, prefix, cancellationToken);
    }

    private async Task<IReadOnlyList<FileId>> ListCoreAsync(int tenantId, string prefix, CancellationToken cancellationToken)
    {
        string directory = prefix[..(prefix.LastIndexOf('/') + 1)];
        string root = FormattableString.Invariant($"{Basket}/{tenantId}/");
        List<FileId> files = [];
        await foreach (var path in tempFolder.EnumerateFilesAsync("*", root + directory, true, cancellationToken).ConfigureAwait(false))
        {
            string key = Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/');
            if (key.StartsWith(root + prefix, StringComparison.Ordinal))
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
        string key = FormattableString.Invariant($"{_schemePrefix}{Basket}/{tenantId}/{path}");
        if (await GetMetadataAsync(key, ct).ConfigureAwait(false) is null) return null;
        return FileId.Parse(key, FileIdFormat.WithoutTimestamp);
    }
}
