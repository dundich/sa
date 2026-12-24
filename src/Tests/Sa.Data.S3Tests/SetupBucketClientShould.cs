using Sa.Data.S3;
using Sa.Data.S3.Fixture;
using Sa.Fixture;

namespace Sa.Data.S3Tests;


public class SetupBucketClientShould(S3BucketClientFixtureDI fixture) : IClassFixture<S3BucketClientFixtureDI>
{
    private IS3BucketClient Client => fixture.Sub;
    private CancellationToken CancellationToken => fixture.CancellationToken;


    [Fact]
    public async Task Crud()
    {
        var fileName = ObjectShould.GetRandomFileName();
        using var data = ObjectShould.GetByteStream(1500);
        var filePutResult = await Client.UploadFileAsync(fileName, ObjectShould.StreamContentType, data, CancellationToken);

        Assert.True(filePutResult);

        var metadata = await Client.HeadObjectAsync(fileName, CancellationToken);
        Assert.Equal(data.Length, metadata?.Length);
        Assert.Equal(fileName, await Client.ListAsync(fileName, CancellationToken).SingleAsync(CancellationToken));
        var entry = await Client.ListEntriesAsync(new S3ListOptions(fileName), CancellationToken).SingleAsync(CancellationToken);
        Assert.Equal(fileName, entry.Key);
        await EnsureFileSame(fileName, data);
        await Client.DeleteFileAsync(fileName, CancellationToken);
    }


    private async Task EnsureFileSame(string fileName, MemoryStream expectedBytes)
    {
        expectedBytes.Seek(0, SeekOrigin.Begin);

        using var getFileResult = await Client.GetFileAsync(fileName, CancellationToken);

        using var memoryStream = FixtureHelper.GetEmptyByteStream(getFileResult.Length);
        var stream = await getFileResult.GetStreamAsync(CancellationToken);
        await stream.CopyToAsync(memoryStream, CancellationToken);


        Assert.Equal(expectedBytes.ToArray(), memoryStream.ToArray());
    }
}
