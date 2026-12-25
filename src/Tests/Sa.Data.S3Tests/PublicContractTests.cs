using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;

namespace Sa.Data.S3Tests;

public sealed class PublicContractTests
{
    [Fact]
    public async Task Factory_IsLazyAndSharesTheClientNameRegistry()
    {
        var services = new ServiceCollection();
        int calls = 0;
        services.AddSaS3BucketClientFromFactory("bucket", _ =>
        {
            calls++;
            return new() { Endpoint = "http://localhost:9000", Bucket = "bucket", AccessKey = "ROOTUSER", SecretKey = "ChangeMe123" };
        });
        Assert.Throws<InvalidOperationException>(() => services.AddSaS3BucketClient("bucket"));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(0, calls);
        var client = Assert.IsAssignableFrom<IS3ObjectTransfers>(provider.GetRequiredKeyedService<IS3BucketClient>("bucket"));
        Assert.Same(client, provider.GetRequiredKeyedService<IS3ObjectTransfers>("bucket"));
        Assert.Equal(1, calls);
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteMatchingAsync("key", "*", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteMatchingAsync("key", "W/\"tag\"", ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.ReadRangeAsync("key", long.MaxValue, 2, static (_, _, _) => Task.CompletedTask, ct));
    }
}
