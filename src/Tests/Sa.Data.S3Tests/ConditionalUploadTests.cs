using Sa.Data.S3;
using System.Net;

namespace Sa.Data.S3Tests;

public sealed class ConditionalUploadTests
{
    private sealed class Handler(bool reject) : HttpMessageHandler
    {
        public int Publications { get; private set; }
        public bool Aborted { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Delete)
            {
                Aborted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            if (TestValue.Required(request.RequestUri).Query == "?uploads")
                return Xml("<InitiateMultipartUploadResult><UploadId>id</UploadId></InitiateMultipartUploadResult>");
            if (request.RequestUri.Query.Contains("partNumber", StringComparison.Ordinal))
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.ETag = new("\"part\"");
                return Task.FromResult(response);
            }
            Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
            Assert.Contains("if-none-match", request.Headers.GetValues("Authorization").Single());
            Publications++;
            return reject ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed))
                : Xml("<CompleteMultipartUploadResult/>");
        }

        private static Task<HttpResponseMessage> Xml(string xml)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml) });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PublishesOnlyWithDestinationCondition(bool empty, bool reject)
    {
        using var handler = new Handler(reject);
        using var client = new S3BucketClient(new HttpClient(handler), new S3BucketSettings
        {
            Bucket = "bucket",
            Endpoint = "https://example.test",
            AccessKey = "test",
            SecretKey = "test"
        });
        using var input = new MemoryStream(empty ? [] : [1, 2]);
        var write = client.CreateNewAsync("test", "application/octet-stream", input, TestContext.Current.CancellationToken);
        if (reject) await Assert.ThrowsAsync<S3DestinationExistsException>(() => write);
        else await write;
        Assert.Equal(1, handler.Publications);
        Assert.Equal(empty || reject, handler.Aborted);
    }
}
