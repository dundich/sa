namespace Sa.Data.S3;

/// <summary>Shortcuts for configuring and using a bucket client.</summary>
public static class S3BucketClientExtensions
{
    /// <summary>Applies settings after configuration binding and before normalization and validation.</summary>
    public static IS3BucketClientBuilder Configure(this IS3BucketClientBuilder builder, Action<S3BucketClientSetupOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        return builder.Options(options => options.Configure(configure));
    }

    /// <summary>Reads object headers, returning null when the key is missing.</summary>
    /// <exception cref="NotSupportedException">The client does not implement IS3ObjectMetadataProvider.</exception>
    public static Task<S3ObjectMetadata?> HeadObjectAsync(this IS3BucketClient client, string fileName, CancellationToken ct = default)
        => Require<IS3ObjectMetadataProvider>(client).HeadObjectAsync(fileName, ct);

    /// <summary>Streams objects with metadata and common prefixes.</summary>
    /// <exception cref="NotSupportedException">The client does not implement IS3ObjectListing.</exception>
    public static IAsyncEnumerable<S3ListEntry> ListEntriesAsync(this IS3BucketClient client, S3ListOptions options,
        CancellationToken cancellationToken = default)
        => Require<IS3ObjectListing>(client).ListEntriesAsync(options, cancellationToken);

    private static T Require<T>(IS3BucketClient client) where T : class
    {
        ArgumentNullException.ThrowIfNull(client);
        return client as T ?? throw new NotSupportedException($"This S3 client does not implement {typeof(T).Name}.");
    }

    /// <summary>Streams keys matching the prefix, or all keys when omitted.</summary>
    public static IAsyncEnumerable<string> ListAsync(this IFileOperations client, string? prefix = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.List(prefix, ct);
    }

    /// <inheritdoc cref="IBucketOperations.CreateBucketAsync(CancellationToken)"/>
    public static Task<bool> CreateBucketAsync(this IBucketOperations client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.CreateBucketAsync(CancellationToken.None);
    }

    /// <inheritdoc cref="IBucketOperations.DeleteBucketAsync(CancellationToken)"/>
    public static Task<bool> DeleteBucketAsync(this IBucketOperations client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.DeleteBucketAsync(CancellationToken.None);
    }

    /// <inheritdoc cref="IBucketOperations.DeleteBucketAsync(bool, CancellationToken)"/>
    public static Task<bool> DeleteBucketAsync(this IBucketOperations client, bool forceDelete)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.DeleteBucketAsync(forceDelete, CancellationToken.None);
    }

    /// <inheritdoc cref="IBucketOperations.IsBucketExistsAsync(CancellationToken)"/>
    public static Task<bool> IsBucketExistsAsync(this IBucketOperations client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.IsBucketExistsAsync(CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.DeleteFileAsync(string, CancellationToken)"/>
    public static Task DeleteFileAsync(this IFileOperations client, string fileName)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.DeleteFileAsync(fileName, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.GetFileAsync(string, CancellationToken)"/>
    public static Task<S3File> GetFileAsync(this IFileOperations client, string fileName)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.GetFileAsync(fileName, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.GetFileStreamAsync(string, CancellationToken)"/>
    public static Task<Stream> GetFileStreamAsync(this IFileOperations client, string fileName)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.GetFileStreamAsync(fileName, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.GetFileUrlAsync(string, TimeSpan, CancellationToken)"/>
    public static Task<string?> GetFileUrlAsync(this IFileOperations client, string fileName, TimeSpan expiration)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.GetFileUrlAsync(fileName, expiration, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.IsFileExistsAsync(string, CancellationToken)"/>
    public static Task<bool> IsFileExistsAsync(this IFileOperations client, string fileName)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.IsFileExistsAsync(fileName, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.UploadFileAsync(string, string, byte[], CancellationToken)"/>
    public static Task<bool> UploadFileAsync(this IFileOperations client, string fileName, string contentType, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.UploadFileAsync(fileName, contentType, data, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.UploadFileAsync(string, string, CancellationToken)"/>
    public static Task<S3Upload> UploadFileAsync(this IFileOperations client, string fileName, string contentType)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.UploadFileAsync(fileName, contentType, CancellationToken.None);
    }

    /// <inheritdoc cref="IFileOperations.UploadFileAsync(string, string, Stream, CancellationToken)"/>
    public static Task<bool> UploadFileAsync(this IFileOperations client, string fileName, string contentType, Stream data)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.UploadFileAsync(fileName, contentType, data, CancellationToken.None);
    }
}
