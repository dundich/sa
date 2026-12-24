namespace Sa.Data.S3.Utils;

internal sealed class HeadBuilder(string accessKey, string region, string service)
{
    // head
    public static readonly string[] S3Headers = // trimmed, lower invariant, ordered
    [
        "host",
        "x-amz-content-sha256",
        "x-amz-date",
    ];


    private readonly string _headerEnd = $"/{region}/{service}/aws4_request, SignedHeaders={string.Join(';', S3Headers)}, Signature=";
    private readonly string _headerStart = $"AWS4-HMAC-SHA256 Credential={accessKey}/";


    private readonly string _scope = $"/{region}/{service}/aws4_request, SignedHeaders=";

    public string BuildAuthorizationValue(DateTimeOffset now, string signature, string[]? headers = null)
    {
        using var builder = new ValueStringBuilder(stackalloc char[512]);

        builder.Append(_headerStart);
        builder.Append(now, Signature.Iso8601Date);
        if (headers == null)
        {
            builder.Append(_headerEnd);
        }
        else
        {
            builder.Append(_scope);
            builder.Append(string.Join(';', headers));
            builder.Append(", Signature=");
        }
        builder.Append(signature);

        return builder.Flush();
    }
}
