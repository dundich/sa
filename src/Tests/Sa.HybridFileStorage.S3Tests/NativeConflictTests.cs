using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;
using System.Net;

namespace Sa.HybridFileStorage.S3Tests;

public sealed class NativeConflictTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ConflictPolicy.Fail, false)]
    [InlineData(ConflictPolicy.Fail, true)]
    [InlineData(ConflictPolicy.Skip, false)]
    [InlineData(ConflictPolicy.Skip, true)]
    [InlineData(ConflictPolicy.Rename, false)]
    [InlineData(ConflictPolicy.Rename, true)]
    [InlineData(ConflictPolicy.Overwrite, false)]
    [InlineData(ConflictPolicy.Overwrite, true)]
    public async Task ExistingDestinationHonorsPolicy(ConflictPolicy policy, bool move)
    {
        using var handler = new Bucket();
        using var services = Create(handler);
        var basket = services.GetRequiredService<IHybridFileStorage>().GetBasket("docs").ForTenant(42);
        var source = basket.File("source.txt");
        var target = basket.File("target.txt");
        var options = new TransferOptions { ConflictPolicy = policy };
        var task = move ? source.MoveToAsync(target, options, TestToken) : source.CopyToAsync(target, options, TestToken);
        if (policy == ConflictPolicy.Fail)
        {
            await Assert.ThrowsAsync<IOException>(() => task);
        }
        else
        {
            var result = await task;
            Assert.Equal(policy == ConflictPolicy.Skip, result.Skipped);
            Assert.Equal(move && !result.Skipped, result.SourceDeleted);
            if (policy == ConflictPolicy.Rename)
            {
                Assert.NotNull(result.Destination);
                Assert.StartsWith("target-", result.Destination.Id.FileName);
                Assert.EndsWith(result.Destination.Id.FileName, handler.Committed);
            }
        }
        Assert.Equal(policy == ConflictPolicy.Overwrite, handler.Overwritten);
        Assert.Equal(move && policy is ConflictPolicy.Rename or ConflictPolicy.Overwrite, handler.Deleted);
        Assert.Equal(policy == ConflictPolicy.Rename ? 2 : 1, handler.Copies);
    }

    [Fact]
    public async Task ChangedSourceIsNotADestinationCollision()
    {
        using var handler = new Bucket { Changed = true };
        using var services = Create(handler);
        var basket = services.GetRequiredService<IHybridFileStorage>().GetBasket("docs").ForTenant(42);
        await Assert.ThrowsAsync<IOException>(() => basket.File("source.txt").MoveToAsync(basket.File("target.txt"),
            new TransferOptions { ConflictPolicy = ConflictPolicy.Rename }, TestToken));
        Assert.False(handler.Deleted);
        Assert.Equal(1, handler.Copies);
    }

    private static ServiceProvider Create(Bucket handler)
    {
        var settings = new S3FileStorageOptions
        {
            Endpoint = "https://example.test",
            Basket = "docs",
            Bucket = "bucket",
            AccessKey = "test",
            SecretKey = "test",
            SupportsConditionalWrites = true
        };
        return new ServiceCollection()
            .AddSingleton(_ => new S3BucketClient(new HttpClient(handler), settings))
            .AddSingleton<IFileStorage>(s => new S3FileStorage(s.GetRequiredService<S3BucketClient>(), settings))
            .AddSaHybridFileStorage().BuildServiceProvider();
    }

    private sealed class Bucket : HttpMessageHandler
    {
        public bool Changed { get; init; }
        public bool Deleted { get; private set; }
        public bool Overwritten { get; private set; }
        public int Copies { get; private set; }
        public string? Committed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.NotNull(request.RequestUri);
            string path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Head)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content.Headers.ContentLength = 3;
                response.Headers.ETag = new(Changed && Copies > 0 ? "\"changed\"" : "\"original\"");
                return Task.FromResult(response);
            }
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("/bucket/docs/42/source.txt", path);
                Deleted = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/bucket/docs/42/source.txt", request.Headers.GetValues("x-amz-copy-source").Single());
            Copies++;
            bool existing = path == "/bucket/docs/42/target.txt";
            if (existing && request.Headers.IfNoneMatch.Any(t => t.Tag == "*"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
            if (!existing) Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
            Overwritten = existing;
            Committed = path;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<CopyObjectResult><ETag>copy</ETag></CopyObjectResult>")
            });
        }
    }
}
