using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;
using System.Net;
using System.Text;

namespace Sa.HybridFileStorage.S3Tests;

public sealed class S3BrowseTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Handler : HttpMessageHandler
    {
        public List<Uri> Lists { get; } = [];
        public int Copies { get; private set; }
        public int ObjectHeads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = TestValue.Required(request.RequestUri);
            if (request.Method == HttpMethod.Head)
            {
                if (uri.AbsolutePath.Contains("docs/", StringComparison.Ordinal)) ObjectHeads++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("abc", Encoding.UTF8, "text/markdown")
                });
            }
            if (request.Method == HttpMethod.Put)
            {
                Copies++;
                Assert.Equal("/bucket/docs/42/a.txt", request.Headers.GetValues("x-amz-copy-source").Single());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<CopyObjectResult><ETag>abc</ETag></CopyObjectResult>")
                });
            }
            Lists.Add(uri);
            string body = uri.Query.Contains("continuation-token=", StringComparison.Ordinal)
                ? Item("c") + Item("d") + "<CommonPrefixes><Prefix>docs/42/sub/</Prefix></CommonPrefixes>"
                : Item("a") + Item("b") + Item("bb") + "<NextContinuationToken>n+/=</NextContinuationToken>";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<ListBucketResult xmlns='urn:s3'>" + body + "</ListBucketResult>")
            });
        }

        private static string Item(string name) =>
            $"<Contents><Key>docs/42/{name}.txt</Key><Size>3</Size><LastModified>2026-01-01T00:00:00Z</LastModified><ETag>abc</ETag></Contents>";
    }

    [Fact]
    public async Task List_UsesBoundedRequestsAndResumesWithinResponseWithoutObjectHeads()
    {
        using var handler = new Handler();
        var options = new S3FileStorageOptions
        {
            Endpoint = "https://example.test",
            Basket = "docs",
            Bucket = "bucket",
            AccessKey = "test",
            SecretKey = "test"
        };
        using var client = new S3BucketClient(new HttpClient(handler), options);
        using var provider = new S3FileStorage(client, options);
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(provider).AddSaHybridFileStorage().BuildServiceProvider();
        var folder = root.GetRequiredService<IHybridFileStorage>().GetBasket("docs").ForTenant(42).Folder();
        var query = new FolderQuery { PageSize = 3 };
        var page = await folder.EnumeratePagesAsync(query, TestToken).FirstAsync(TestToken);
        Assert.Equal(2, handler.Lists.Count);
        Assert.Contains("max-keys=3", handler.Lists[0].Query);
        Assert.Contains("delimiter=%2F", handler.Lists[0].Query);
        Assert.Contains("continuation-token=n%2B%2F%3D", handler.Lists[1].Query);
        Assert.Equal(3, page.Items[0].Length);
        Assert.NotNull(page.Items[0].LastModifiedAt);
        Assert.Equal("abc", page.Items[0].ETag);
        Assert.NotNull(page.ContinuationToken);
        var next = query with { ContinuationToken = page.ContinuationToken };
        var rest = await folder.EnumeratePagesAsync(next, TestToken).SingleAsync(TestToken);
        Assert.Equal(["c.txt", "d.txt", "sub"], rest.Items.Select(e => e.Name));
        Assert.Equal(StorageEntryKind.Folder, rest.Items[^1].Kind);
        Assert.Equal(2, handler.Lists.Count);
        Assert.Equal(0, handler.ObjectHeads);
        var extended = await folder.EnumerateFilesAsync(query with { Metadata = MetadataLevel.Extended }, TestToken).FirstAsync(TestToken);
        Assert.Equal(1, handler.ObjectHeads);
        Assert.StartsWith("text/markdown", extended.ContentType);
    }

    [Fact]
    public async Task NativeCopy_ResolvesOnceAndDoesNotDownload()
    {
        using var handler = new Handler();
        var options = new S3FileStorageOptions
        {
            Endpoint = "https://example.test",
            Basket = "docs",
            Bucket = "bucket",
            AccessKey = "test",
            SecretKey = "test"
        };
        using var client = new S3BucketClient(new HttpClient(handler), options);
        using var provider = new S3FileStorage(client, options);
        using var root = new ServiceCollection().AddSingleton<IFileStorage>(provider).AddSaHybridFileStorage().BuildServiceProvider();
        var folder = root.GetRequiredService<IHybridFileStorage>().GetBasket("docs").ForTenant(42).Folder();
        var copy = await folder.File("a.txt").CopyToAsync(folder.File("b.txt"), TestToken);
        Assert.Equal("b.txt", copy.Id.FileName);
        Assert.Equal(1, handler.ObjectHeads);
        Assert.Equal(1, handler.Copies);
        Assert.Empty(handler.Lists);
    }
}
