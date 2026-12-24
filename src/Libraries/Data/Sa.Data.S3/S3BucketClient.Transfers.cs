using Sa.Data.S3.Utils;
using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;

namespace Sa.Data.S3;

public sealed partial class S3BucketClient
{
    internal async Task ReadRangeAsync(string key, long offset, long length,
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

    internal async Task CopyObjectAsync(string source, string destination, S3ObjectMetadata metadata, CancellationToken ct)
    {
        string encoded = UrlUtils.UrlEncodeName(destination);
        string from = $"/{Bucket.ToLowerInvariant()}/{UrlUtils.UrlEncodeName(source)}";
        if (metadata.Length <= 5L * 1024 * 1024 * 1024)
        {
            using var request = CreateRequest(HttpMethod.Put, destination);
            await CopyPartAsync(request, from, metadata.ETag, ct).ConfigureAwait(false);
            return;
        }
        if (metadata.ETag == null || metadata.Length == null) throw new IOException("Multipart copy requires length and ETag.");
        await using var upload = await MultipartStart(destination, metadata.ContentType ?? "application/octet-stream", ct).ConfigureAwait(false);
        long size = metadata.Length.Value;
        long block = Math.Max(64L << 20, (size + 9999) / 10000);
        for (long start = 0; start < size; start += block)
        {
            long end = Math.Min(size, start + block) - 1;
            var url = FormattableString.Invariant($"{_bucket}/{encoded}?partNumber={start / block + 1}&uploadId={UrlUtils.EncodeQueryValue(upload.UploadId)}");
            using var request = new HttpRequestMessage(HttpMethod.Put, url);
            request.Headers.Add("x-amz-copy-source-range", FormattableString.Invariant($"bytes={start}-{end}"));
            var tag = await CopyPartAsync(request, from, metadata.ETag, ct).ConfigureAwait(false);
            upload.AddPart(tag, end - start + 1);
        }
        if (!await upload.CompleteAsync(ct).ConfigureAwait(false)) throw new IOException("Multipart copy failed.");
    }

    private async Task<string> CopyPartAsync(HttpRequestMessage request, string from, string? etag, CancellationToken ct)
    {
        request.Headers.Add("x-amz-copy-source", from);
        if (etag != null) request.Headers.Add("x-amz-copy-source-if-match", etag);
        request.Content = new ByteArrayContent([]);
        using var response = await SendAsync(request, HashHelper.EmptyPayloadHash, ct).ConfigureAwait(false);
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
