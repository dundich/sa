using Sa.Fixture;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;

namespace Sa.HybridFileStorage.FileSystemTests;

public class FileSystemStorageTests(FileSystemStorageTests.Fixture fixture)
    : IClassFixture<FileSystemStorageTests.Fixture>
{
    public sealed class Fixture : SaFixture<IFileStorage>
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), $"fs_storage_{Path.GetRandomFileName()}");

        public Fixture()
        {
            SetupServices = (services, cfg) => services.AddFsStorage(_root);
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try { Directory.Delete(_root, true); } catch { /* best effort */ }
        }
    }

    private IFileStorage Storage => fixture.Sub;


    [Fact]
    public async Task Crud()
    {
        var metadata = new UploadFileInput { FileName = "test.bin", TenantId = 1 };
        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        var result = await Storage.UploadAsync(metadata, fileContent, fixture.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Id.ToString());

        bool canProcessed = Storage.CanProcess(result.Id.ToString());
        Assert.True(canProcessed);

        var meta = await Storage.GetMetadataAsync(result.Id.ToString(), fixture.CancellationToken);
        Assert.NotNull(meta);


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


    [Fact]
    public async Task CrudEx()
    {
        var metadata = new UploadFileInput
        {
            FileName = "/api/files/download/file/var/www/uploads/image.bin",
            TenantId = 1
        };

        using MemoryStream fileContent = FixtureHelper.GetByteStream();

        var result = await Storage.UploadAsync(metadata, fileContent, fixture.CancellationToken);

        Assert.NotNull(result);
        Assert.NotEmpty(result.Id.ToString());

        bool canProcessed = Storage.CanProcess(result.Id.ToString());
        Assert.True(canProcessed);

        var meta = await Storage.GetMetadataAsync(result.Id.ToString(), fixture.CancellationToken);
        Assert.NotNull(meta);

        var isSame = await EnsureFileSame(result.Id.ToString(), fileContent);
        Assert.True(isSame);

        var isDeleted = await Storage.DeleteAsync(result.Id.ToString(), fixture.CancellationToken);

        Assert.True(isDeleted);
    }
}
