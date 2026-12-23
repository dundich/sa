using Sa.Data.S3;
using Sa.Fixture;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;

namespace Sa.HybridFileStorage.S3Tests;

/// <summary>
/// End-to-end probing of a basket backed by two S3 buckets: the chain is
/// [bucket-a, bucket-b] in registration order, reads continue to bucket-b on a miss in
/// bucket-a (same storage type), and uploads are first-wins into bucket-a.
/// </summary>
public sealed class S3BasketFailoverTests(S3TwoBucketsFixture fixture) : IClassFixture<S3TwoBucketsFixture>
{
    private IHybridFileStorage Storage => fixture.Sub;
    private CancellationToken CancellationToken => fixture.CancellationToken;

    [Fact]
    public async Task SignedUrl_OnlyForStoredObjects()
    {
        await EnsureBucketAsync("bucket-a");
        var storage = Storage.Storages.First();
        var urls = Assert.IsAssignableFrom<IFileUrlProvider>(storage);
        var lifetime = TimeSpan.FromMinutes(5);
        var input = new UploadFileInput { FileName = "link.txt", Mode = FileWriteMode.CreateNew };
        await Assert.ThrowsAsync<NotSupportedException>(() => storage.UploadAsync(input, Stream.Null, CancellationToken));
        Assert.Null(await urls.TryGetDownloadUrlAsync(FileId.Parse("s3://share/1/link.txt"), lifetime, CancellationToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            urls.GetDownloadUrlAsync(FileId.Parse("s3://share/1/link.txt"), lifetime, CancellationToken));
        await DirectPutInBucketAsync("bucket-a", "share/1/link.txt");
        var url = await urls.TryGetDownloadUrlAsync(FileId.Parse("s3://share/1/link.txt"), lifetime, CancellationToken);
        Assert.NotNull(url);
        Assert.Contains("X-Amz-Expires=300", url.Query, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Chain_ContainsBothStorages_OfTheSameBasket()
    {
        var storages = Storage.Storages.ToArray();

        Assert.Equal(2, storages.Length);
        Assert.All(storages, s => Assert.Equal("share", s.Basket));
        Assert.All(storages, s => Assert.True(s.CanProcess("s3://share/1/x.txt")));
    }

    [Fact]
    public async Task Upload_WritesToTheFirstBucketOfTheBasket()
    {
        var metadata = new UploadFileInput { FileName = "from-hybrid.txt", TenantId = 1 };
        using var fileContent = FixtureHelper.GetByteStream(1024);

        var result = await Storage.UploadAsync("share", metadata, fileContent, CancellationToken);

        Assert.StartsWith("s3://share/1/from-hybrid.txt", result.Id.ToString(), StringComparison.Ordinal);
        Assert.True(await IsInBucketAsync("bucket-a", result.Id.ToString()));
        Assert.False(await IsInBucketAsync("bucket-b", result.Id.ToString()));
    }

    [Fact]
    public async Task Download_ServesFromTheFirstBucket_WhenTheFileIsThere()
    {
        await EnsureBucketAsync("bucket-a");
        await DirectPutInBucketAsync("bucket-a", "share/1/first-only.txt");

        using var downloaded = new MemoryStream();
        var isDownloaded = await Storage.TryDownloadAsync(
            FileId.Parse("s3://share/1/first-only.txt"),
            (stream, ct) => stream.CopyToAsync(downloaded, ct),
            CancellationToken);

        Assert.True(isDownloaded);
        Assert.Equal(1024, downloaded.Length);
    }

    [Fact]
    public async Task Download_ProbesTheSecondBucket_WhenTheFirstBucketMisses()
    {
        // The file exists in bucket-b only; the first storage misses (the object is not in
        // bucket-a) and the chain — both storages are type "s3" — continues to bucket-b.
        await EnsureBucketAsync("bucket-a");
        await EnsureBucketAsync("bucket-b");
        await DirectPutInBucketAsync("bucket-b", "share/1/only-in-second.txt");

        using var downloaded = new MemoryStream();
        var isDownloaded = await Storage.TryDownloadAsync(
            FileId.Parse("s3://share/1/only-in-second.txt"),
            (stream, ct) => stream.CopyToAsync(downloaded, ct),
            CancellationToken);

        Assert.True(isDownloaded);
        Assert.Equal(1024, downloaded.Length);
    }

    [Fact]
    public async Task Metadata_RequiresAnExistingObject()
    {
        await EnsureBucketAsync("bucket-a");
        await EnsureBucketAsync("bucket-b");
        const string Key = "share/1/metadata.bin";
        Assert.Null(await Storage.TryGetInfoAsync(FileId.Parse("s3://" + Key), CancellationToken));
        await DirectPutInBucketAsync("bucket-b", Key, "application/x-sa-test");
        var info = await Storage.GetInfoAsync(FileId.Parse("s3://" + Key), CancellationToken);
        Assert.Equal(1024, info.Length);
        Assert.Equal("application/x-sa-test", info.ContentType);
        Assert.NotNull(info.ETag);
        Assert.NotNull(info.LastModifiedAt);
        Assert.True(Storage.Storages.First().Capabilities.HasFlag(StorageCapabilities.SignedUrl));
        Assert.True(await Storage.TryDeleteAsync(FileId.Parse("s3://" + Key), CancellationToken));
        Assert.False(await Storage.TryDeleteAsync(FileId.Parse("s3://" + Key), CancellationToken));
    }

    private async Task EnsureBucketAsync(string bucket)
    {
        using var client = new S3BucketClient(new HttpClient(), fixture.CreateSettings(bucket));
        if (!await client.IsBucketExistsAsync(CancellationToken))
        {
            await client.CreateBucketAsync(CancellationToken);
        }
    }

    private async Task DirectPutInBucketAsync(string bucket, string filePath, string contentType = FixtureHelper.StreamContentType)
    {
        using var client = new S3BucketClient(new HttpClient(), fixture.CreateSettings(bucket));
        using var data = FixtureHelper.GetByteStream(1024);
        var uploaded = await client.UploadFileAsync(filePath, contentType, data, CancellationToken);
        Assert.True(uploaded);
    }

    private async Task<bool> IsInBucketAsync(string bucket, string fileId)
    {
        using var client = new S3BucketClient(new HttpClient(), fixture.CreateSettings(bucket));
        var filePath = fileId[(fileId.IndexOf("://", StringComparison.Ordinal) + 3)..];
        return await client.IsFileExistsAsync(filePath, CancellationToken);
    }
}
