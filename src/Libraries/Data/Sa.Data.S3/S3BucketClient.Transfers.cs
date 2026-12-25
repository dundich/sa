using Sa.Data.S3.Utils;
using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;

namespace Sa.Data.S3;

/// <summary>Conditional creation failed. For conditional copies, check the source ETag before inferring a destination collision.</summary>
public sealed class S3DestinationExistsException : IOException;

/// <summary>Source bucket, destination create-only mode, pre-commit check and cumulative multipart progress.</summary>
public sealed record S3CopyConditions(string Bucket, bool CreateOnly, Action Check, Action<long>? Progress);

/// <summary>Optional native operations on a bucket. The caller retains ownership of upload streams.</summary>
public interface IS3ObjectTransfers : IS3BucketClient, IS3ObjectMetadataProvider
{
    /// <summary>Await consume with the requested byte window and the full object size if known.</summary>
    Task ReadRangeAsync(string key, long offset, long length, Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct);
    /// <summary>Delete only the version matching the strong quoted ETag.</summary>
    Task DeleteMatchingAsync(string key, string etag, CancellationToken ct);
    /// <summary>Create an object without replacing an existing key.</summary>
    Task CreateNewAsync(string key, string type, Stream data, CancellationToken ct);
    /// <summary>Copy into this bucket. Use metadata from the source and supply conditions for a different source bucket.</summary>
    Task CopyObjectAsync(string source, string destination, S3ObjectMetadata metadata, S3CopyConditions? conditions, CancellationToken ct);
}

public sealed partial class S3BucketClient : IS3ObjectTransfers
{
    /// <inheritdoc/>
    public Task ReadRangeAsync(string key, long offset, long length,
        Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(consume);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length - 1, long.MaxValue - offset);
        return ReadRangeCoreAsync(key, offset, length, consume, ct);
    }

    private async Task ReadRangeCoreAsync(string key, long offset, long length,
        Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Get, key);
        request.Headers.Range = new RangeHeaderValue(offset, offset + (length - 1));
        using var response = await SendAsync(request, HashHelper.EmptyPayloadHash, ct).ConfigureAwait(false);
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FileNotFoundException();
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && range?.Length <= offset)
        {
            await consume(Stream.Null, range.Length, ct).ConfigureAwait(false);
            return;
        }
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.From != offset || range.To - offset >= length)
            throw new IOException("S3 did not return the requested range.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await consume(stream, range.Length, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task DeleteMatchingAsync(string key, string etag, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!EntityTagHeaderValue.TryParse(etag, out var tag) || tag.IsWeak || tag.Tag == "*")
            throw new ArgumentException("Expected a strong quoted ETag.", nameof(etag));
        return DeleteMatchingCoreAsync(key, etag, ct);
    }

    private async Task DeleteMatchingCoreAsync(string key, string etag, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Delete, key);
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await SendAsync(request, HashHelper.EmptyPayloadHash, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NoContent)
            throw new IOException($"Conditional S3 delete was not confirmed ({response.StatusCode}).");
    }

    /// <inheritdoc/>
    public Task CreateNewAsync(string key, string type, Stream data, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(data);
        return CreateNewCoreAsync(key, type, data, ct);
    }

    private async Task CreateNewCoreAsync(string key, string type, Stream data, CancellationToken ct)
    {
        await using var upload = await MultipartStart(key, type, ct).ConfigureAwait(false);
        if (!await upload.AddPartsAsync(data, ct).ConfigureAwait(false))
            throw new IOException("S3 part upload failed.");
        if (upload.Written > 0)
        {
            if (!await upload.CompleteAsync(true, ct).ConfigureAwait(false)) throw new IOException("S3 upload failed.");
            return;
        }

        // A zero-part multipart upload cannot complete. DisposeAsync aborts it.
        using var request = CreateRequest(HttpMethod.Put, key);
        request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        request.Content = new ByteArrayContent([]);
        request.Content.Headers.Add("content-type", type);
        using var response = await SendAsync(request, HashHelper.EmptyPayloadHash, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed) throw new S3DestinationExistsException();
        response.EnsureSuccessStatusCode();
    }

    /// <inheritdoc/>
    public Task CopyObjectAsync(string source, string destination, S3ObjectMetadata metadata,
        S3CopyConditions? conditions, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        if (metadata.Length < 0) throw new ArgumentOutOfRangeException(nameof(metadata));
        if (conditions != null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(conditions.Bucket);
            ArgumentNullException.ThrowIfNull(conditions.Check);
        }
        return CopyObjectCoreAsync(source, destination, metadata, conditions, ct);
    }

    private async Task CopyObjectCoreAsync(string source, string destination, S3ObjectMetadata metadata,
        S3CopyConditions? conditions, CancellationToken ct)
    {
        string from = $"/{(conditions?.Bucket ?? Bucket).ToLowerInvariant()}/{UrlUtils.UrlEncodeName(source)}";
        conditions?.Check();
        if (metadata.Length <= 5L * 1024 * 1024 * 1024)
        {
            using var request = CreateRequest(HttpMethod.Put, destination);
            if (conditions?.CreateOnly == true) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            await CopyPartAsync(request, from, metadata.ETag, ct).ConfigureAwait(false);
            return;
        }
        if (metadata.ETag == null || metadata.Length == null) throw new IOException("Multipart copy requires length and ETag.");
        await CopyMultipartAsync(from, destination, metadata, conditions, ct).ConfigureAwait(false);
    }

    private async Task CopyMultipartAsync(string from, string destination, S3ObjectMetadata metadata,
        S3CopyConditions? conditions, CancellationToken ct)
    {
        string encoded = UrlUtils.UrlEncodeName(destination);
        long size = metadata.Length ?? throw new IOException("Missing object length.");
        long block = Math.Max(64L << 20, (size - 1) / 10000 + 1);
        if (block > 5L << 30) throw new IOException("Object exceeds multipart copy limits.");
        await using var upload = await MultipartStart(destination, metadata.ContentType ?? "application/octet-stream", ct).ConfigureAwait(false);
        for (long start = 0; start < size; start += block)
        {
            ct.ThrowIfCancellationRequested();
            conditions?.Check();
            long end = Math.Min(size, start + block) - 1;
            var url = FormattableString.Invariant($"{_bucket}/{encoded}?partNumber={start / block + 1}&uploadId={UrlUtils.EncodeQueryValue(upload.UploadId)}");
            using var request = new HttpRequestMessage(HttpMethod.Put, url);
            request.Headers.Add("x-amz-copy-source-range", FormattableString.Invariant($"bytes={start}-{end}"));
            var tag = await CopyPartAsync(request, from, metadata.ETag, ct).ConfigureAwait(false);
            upload.AddPart(tag, end - start + 1);
            conditions?.Progress?.Invoke(upload.Written);
        }
        ct.ThrowIfCancellationRequested();
        conditions?.Check();
        if (!await upload.CompleteAsync(conditions?.CreateOnly == true, ct).ConfigureAwait(false))
            throw new IOException("Multipart copy failed.");
    }

    private async Task<string> CopyPartAsync(HttpRequestMessage request, string from, string? etag, CancellationToken ct)
    {
        request.Headers.Add("x-amz-copy-source", from);
        if (etag != null) request.Headers.Add("x-amz-copy-source-if-match", etag);
        request.Content = new ByteArrayContent([]);
        using var response = await SendAsync(request, HashHelper.EmptyPayloadHash, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed && request.Headers.IfNoneMatch.Count != 0)
            throw new S3DestinationExistsException();
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = XmlStreamReader.CreateReader(stream);
        var root = await XElement.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false);
        if (root.Name.LocalName is not ("CopyPartResult" or "CopyObjectResult"))
            throw new IOException("S3 rejected the copy.");
        return root.Elements().FirstOrDefault(e => e.Name.LocalName == "ETag")?.Value
            ?? throw new IOException("S3 returned no copy tag.");
    }
}
