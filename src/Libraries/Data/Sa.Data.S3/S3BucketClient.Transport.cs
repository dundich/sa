using Sa.Data.S3.Utils;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;

namespace Sa.Data.S3;

/// <summary>
/// Transport functions
/// </summary>
public partial class S3BucketClient
{

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private HttpRequestMessage CreateRequest(HttpMethod method, string? fileName = null)
    {
        var url = UrlUtils.BuildFileUrl(_bucket, fileName);
        return new HttpRequestMessage(method, new Uri(url, UriKind.Absolute));
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string payloadHash, CancellationToken ct)
    {
        if (_disposed)
        {
            Errors.Disposed();
        }

        var now = _timeProvider.GetUtcNow();

        var headers = request.Headers;
        headers.Add("host", _host);
        headers.Add("x-amz-content-sha256", payloadHash);
        headers.Add("x-amz-date", now.ToString(Signature.Iso8601DateTime, CultureInfo.InvariantCulture));

        if (_useHttp2)
        {
            request.Version = HttpVersion.Version20;
        }

        string[]? signed = headers.Contains("x-amz-copy-source") || headers.Contains("If-Match") || headers.Contains("If-None-Match")
            ? headers.Select(h => h.Key.ToLowerInvariant()).Where(h => h is "host" or "if-match" or "if-none-match" || h.StartsWith("x-amz-", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToArray()
            : null;
        var signature = _signature.Calculate(request, payloadHash, signed ?? HeadBuilder.S3Headers, now);

        headers.TryAddWithoutValidation("Authorization", _headBuilder.BuildAuthorizationValue(now, signature, signed));

        return _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }
}
