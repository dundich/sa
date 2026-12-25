using Sa.Data.S3;
using System.Net;

namespace Sa.Data.S3Tests;

public sealed class CopyObjectTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Handler(bool reject) : HttpMessageHandler
    {
        public int Parts { get; private set; }
        public bool Aborted { get; private set; }
        public long Next { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete)
            {
                Aborted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (request.Method == HttpMethod.Post)
            {
                if (TestValue.Required(request.RequestUri).Query == "?uploads")
                    return Xml("<InitiateMultipartUploadResult><UploadId>id</UploadId></InitiateMultipartUploadResult>");
                return Xml(reject ? "<Error/>" : "<CompleteMultipartUploadResult/>");
            }
            var headers = request.Headers;
            Assert.Equal("/bucket/a%20b", headers.GetValues("x-amz-copy-source").Single());
            Assert.Contains("x-amz-copy-source;x-amz-copy-source-if-match;x-amz-copy-source-range", headers.GetValues("Authorization").Single());
            string range = headers.GetValues("x-amz-copy-source-range").Single();
            Assert.StartsWith($"bytes={Next}-", range);
            Next = long.Parse(range.Split('-')[1], System.Globalization.CultureInfo.InvariantCulture) + 1;
            Parts++;
            return Xml("<CopyPartResult><ETag>part</ETag></CopyPartResult>");
        }

        private static Task<HttpResponseMessage> Xml(string xml)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml) });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultipartCopy_UsesContiguousRangesAndChecksEmbeddedErrors(bool reject)
    {
        using var handler = new Handler(reject);
        using var client = new S3BucketClient(new HttpClient(handler), new S3BucketSettings
        {
            Bucket = "bucket",
            Endpoint = "https://example.test",
            AccessKey = "test",
            SecretKey = "test"
        });
        const long size = (5L << 30) + 1;
        var task = client.CopyObjectAsync("a b", "target", new(size, null, "tag", null), null, TestToken);
        if (reject) await Assert.ThrowsAsync<IOException>(() => task);
        else await task;
        Assert.Equal(81, handler.Parts);
        Assert.Equal(size, handler.Next);
        Assert.Equal(reject, handler.Aborted);
    }
}
