using Sa.Data.S3.Utils;
using System.Net;
using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Sa.Data.S3;

/// <summary>ListObjectsV2 parameters. MaxKeys limits one response, including common prefixes.</summary>
public sealed record S3ListOptions(string? Prefix = null, string? Delimiter = null, int MaxKeys = 1000);

/// <summary>Object metadata from LIST or a CommonPrefixes entry without metadata.</summary>
public sealed record S3ListEntry(string Key, bool IsPrefix, S3ObjectMetadata? Metadata);

/// <summary>Optional paged ListObjectsV2 support.</summary>
public interface IS3ObjectListing
{
    /// <summary>Streams objects and common prefixes. Stopping early avoids fetching later pages.</summary>
    IAsyncEnumerable<S3ListEntry> ListEntriesAsync(S3ListOptions options, CancellationToken cancellationToken = default);
}

public sealed partial class S3BucketClient
{
    /// <inheritdoc />
    public IAsyncEnumerable<S3ListEntry> ListEntriesAsync(S3ListOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxKeys is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(options));
        return ListEntriesCoreAsync(options, cancellationToken);
    }

    private async IAsyncEnumerable<S3ListEntry> ListEntriesCoreAsync(S3ListOptions options, [EnumeratorCancellation] CancellationToken ct)
    {
        string? token = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var root = await ReadListPageAsync(BuildListUrl(options.Prefix, token, options), ct).ConfigureAwait(false);
            var ns = root.Name.Namespace;
            foreach (var item in root.Elements())
            {
                ct.ThrowIfCancellationRequested();
                if (item.Name == ns + "Contents")
                {
                    var metadata = new S3ObjectMetadata((long?)item.Element(ns + "Size"), null,
                        (string?)item.Element(ns + "ETag"), (DateTimeOffset?)item.Element(ns + "LastModified"));
                    yield return new(Required(item, "Key"), false, metadata);
                }
                else if (item.Name == ns + "CommonPrefixes")
                {
                    yield return new(Required(item, "Prefix"), true, null);
                }
            }

            var next = (string?)root.Element(ns + "NextContinuationToken");
            if (next != null && next == token) throw new InvalidDataException("Repeated S3 continuation token.");
            if (string.IsNullOrEmpty(next) && (bool?)root.Element(ns + "IsTruncated") == true)
                throw new InvalidDataException("Truncated S3 page without a continuation token.");
            token = next;
        }
        while (!string.IsNullOrEmpty(token));
    }

    private static string Required(XElement item, string name)
        => item.Element(item.Name.Namespace + name)?.Value ?? throw new InvalidDataException("Missing S3 list key.");

    private async Task<XElement> ReadListPageAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await SendAsync(request, HashHelper.EmptyPayloadHash, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            await Errors.UnexpectedResultAsync(response, ct).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = XmlStreamReader.CreateReader(stream);
        return await XElement.LoadAsync(reader, LoadOptions.None, ct).ConfigureAwait(false);
    }
}
