using Sa.Fixture;
using Sa.HybridFileStorage.Domain;

namespace Sa.HybridFileStorage.S3Tests;

public class S3FileStorageTests(S3FileStorageFixture fixture) : IClassFixture<S3FileStorageFixture>
{
    private IFileStorage Storage => fixture.Sub;

    [Fact]
    public async Task Crud()
    {
        var metadata = new UploadFileInput { FileName = "test.txt", TenantId = 1 };
        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        var result = await Storage.UploadAsync(metadata, fileContent, fixture.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Id.ToString());

        bool canProcessed = Storage.CanProcess(result.Id.ToString());
        Assert.True(canProcessed);

        var isSame = await EnsureFileSame(result.Id.ToString(), fileContent);
        Assert.True(isSame);

        var isDeleted = await Storage.DeleteAsync(result.Id.ToString(), fixture.CancellationToken);

        Assert.True(isDeleted);

        isSame = await EnsureFileSame(result.Id.ToString(), fileContent);

        Assert.False(isSame);
    }

    private async Task<bool> EnsureFileSame(string fileName, MemoryStream expectedBytes)
    {
        expectedBytes.Seek(0, SeekOrigin.Begin);

        using MemoryStream memoryStream = new();

        var isDownloaded = await Storage.DownloadAsync(fileName
            , (stream, ct) => stream.CopyToAsync(memoryStream, ct)
            , fixture.CancellationToken);

        if (isDownloaded)
        {
            Assert.Equal(expectedBytes.ToArray(), memoryStream.ToArray());
        }

        return isDownloaded;
    }
}
