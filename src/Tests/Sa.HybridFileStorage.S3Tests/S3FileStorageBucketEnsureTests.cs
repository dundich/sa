using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;

namespace Sa.HybridFileStorage.S3Tests;

/// <summary>
/// Bucket initialization is retried, not cached forever: a transient S3 error or one cancelled
/// first upload must not poison every later upload (the previous lazy <c>Task</c> kept the faulted
/// result — and the first caller's cancellation token — for the lifetime of the storage).
/// </summary>
public sealed class S3FileStorageBucketEnsureTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ParsedPath_PassesTheOriginalKeyToEveryClientOperation()
    {
        var client = new FakeS3BucketClient { FileExists = true };
        using var provider = new ServiceCollection()
            .AddSingleton<IFileStorage>(new S3FileStorage(client, new S3FileStorageOptions()))
            .AddSaHybridFileStorage().BuildServiceProvider();
        string key = $"share/42/reports/{Guid.NewGuid():N}.pdf";
        var file = provider.GetRequiredService<IHybridFileStorage>().File(FilePath.Parse(key));
        var id = (await file.UploadAsync(Stream.Null, Token)).Id;
        Assert.Equal("s3://" + key, id.ToString());
        Assert.True(await file.ExistsAsync(Token));
        Assert.Equal(file.Path, (await file.GetInfoAsync(Token)).FileName);
        await file.DownloadAsync(Stream.Null, Token);
        await file.DeleteAsync(Token);
        Assert.True(client.Keys.Count >= 5);
        Assert.All(client.Keys, sent => Assert.Same(key, sent));
    }

    [Fact]
    public async Task ClientWithoutOptionalCapabilitiesReportsUnsupportedOperations()
    {
        IS3BucketClient client = new FakeS3BucketClient();
        await Assert.ThrowsAsync<NotSupportedException>(() => client.HeadObjectAsync("key", Token));
        Assert.Throws<NotSupportedException>(() => client.ListEntriesAsync(new S3ListOptions(), Token));
    }

    [Fact]
    public async Task Upload_RequiresAcknowledgement()
    {
        var client = new FakeS3BucketClient { RejectUpload = true };
        var storage = new S3FileStorage(client, new S3FileStorageOptions());
        var input = new UploadFileInput { FileName = "rejected.txt" };
        await Assert.ThrowsAsync<IOException>(() => storage.UploadAsync(input, Stream.Null, Token));
    }

    [Fact]
    public async Task Upload_RetriesBucketInitialization_AfterTransientFailure()
    {
        // Arrange — the first bucket check fails the way a transient S3 outage would.
        var client = new FakeS3BucketClient { FailFirstBucketCheck = true };
        var storage = new S3FileStorage(client, new S3FileStorageOptions());
        var input = new UploadFileInput { FileName = "x.txt", TenantId = 1 };

        // Act & Assert — the first upload surfaces the error...
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.UploadAsync(input, new MemoryStream([1, 2, 3]), Token));

        // ...and the second one retries the initialization instead of replaying the failure.
        StorageResult result = await storage.UploadAsync(input, new MemoryStream([1, 2, 3]), Token);

        Assert.Equal("s3://share/1/x.txt", result.Id.ToString());
        Assert.Equal(2, client.BucketChecks);
        Assert.True(client.BucketCreated);
    }

    [Fact]
    public async Task Upload_CancelledDuringBucketInitialization_RetriesOnTheNextUpload()
    {
        // Arrange — the first bucket check hangs until the caller cancels.
        var client = new FakeS3BucketClient { HangFirstBucketCheck = true };
        var storage = new S3FileStorage(client, new S3FileStorageOptions());
        var input = new UploadFileInput { FileName = "x.txt", TenantId = 1 };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Task<StorageResult> first = storage.UploadAsync(input, new MemoryStream([1, 2, 3]), cts.Token);

        // Act — the caller gives up on the initialization...
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

        // ...and the next upload is not stuck on the cancelled attempt.
        StorageResult result = await storage.UploadAsync(input, new MemoryStream([1, 2, 3]), Token);

        Assert.Equal("s3://share/1/x.txt", result.Id.ToString());
        Assert.Equal(2, client.BucketChecks);
        Assert.True(client.BucketCreated);
    }

    [Fact]
    public async Task CanProcess_RequiresThisBasketAndAValidFileId()
    {
        var client = new FakeS3BucketClient();
        var storage = new S3FileStorage(client, new S3FileStorageOptions());

        Assert.True(storage.CanProcess("s3://share/1/file.txt"));
        Assert.False(storage.CanProcess("s3://other/1/file.txt"));
        Assert.False(storage.CanProcess("s3://share/not-a-tenant/file.txt"));

        Assert.False(await storage.DeleteAsync("s3://other/1/file.txt", Token));
        Assert.Equal(0, client.DeleteCalls);
    }

    [Fact]
    public async Task Delete_MissingObject_ReturnsFalse()
    {
        var client = new FakeS3BucketClient { FileExists = false };
        var storage = new S3FileStorage(
            client,
            new S3FileStorageOptions());

        bool deleted = await storage.DeleteAsync("s3://share/1/missing.txt", Token);

        Assert.False(deleted);
        Assert.Equal(1, client.FileExistenceChecks);
        Assert.Equal(0, client.DeleteCalls);
    }

    [Fact]
    public async Task Delete_ExistingObject_ReturnsTrue()
    {
        var client = new FakeS3BucketClient { FileExists = true };
        var storage = new S3FileStorage(
            client,
            new S3FileStorageOptions());

        bool deleted = await storage.DeleteAsync("s3://share/1/existing.txt", Token);

        Assert.True(deleted);
        Assert.Equal(1, client.FileExistenceChecks);
        Assert.Equal(1, client.DeleteCalls);
    }

    /// <summary>
    /// An <see cref="IS3BucketClient"/> whose bucket lifecycle can be made to fail or hang once,
    /// so bucket initialization is observable without Docker. Object operations are not exercised
    /// by these tests and throw.
    /// </summary>
    private sealed class FakeS3BucketClient : IS3BucketClient
    {
        public List<string> Keys { get; } = [];
        private int _bucketChecks;
        private volatile bool _bucketCreated;

        public bool FailFirstBucketCheck { get; init; }

        public bool HangFirstBucketCheck { get; init; }

        public bool FileExists { get; init; }

        public bool BucketCreated => _bucketCreated;

        public int BucketChecks => Volatile.Read(ref _bucketChecks);

        public int FileExistenceChecks { get; private set; }

        public int DeleteCalls { get; private set; }

        public string Bucket => "mybucket";

        public Uri Endpoint => new("http://localhost:9000");

        public async Task<bool> IsBucketExistsAsync(CancellationToken ct)
        {
            int call = Interlocked.Increment(ref _bucketChecks);

            if (call == 1 && FailFirstBucketCheck)
            {
                throw new InvalidOperationException("S3 is unavailable.");
            }

            if (call == 1 && HangFirstBucketCheck)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return _bucketCreated;
        }

        public Task<bool> CreateBucketAsync(CancellationToken ct)
        {
            _bucketCreated = true;
            return Task.FromResult(true);
        }

        public bool RejectUpload { get; init; }

        public Task<bool> UploadFileAsync(string fileName, string contentType, Stream data, CancellationToken ct)
        {
            Keys.Add(fileName);
            return Task.FromResult(!RejectUpload);
        }

        public string BuildFileUrl(string fileName) => $"http://localhost:9000/mybucket/{fileName}";

        public Task<bool> DeleteBucketAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> DeleteBucketAsync(bool forceDelete, CancellationToken ct) => throw new NotSupportedException();

        public string BuildFileUrl(string fileName, TimeSpan expiration) => throw new NotSupportedException();

        public Task DeleteFileAsync(string fileName, CancellationToken ct)
        {
            Keys.Add(fileName);
            DeleteCalls++;
            return Task.CompletedTask;
        }

        public Task<S3File> GetFileAsync(string fileName, CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> GetFileStreamAsync(string fileName, CancellationToken ct)
        {
            Keys.Add(fileName);
            return Task.FromResult<Stream>(new MemoryStream());
        }

        public Task<string?> GetFileUrlAsync(string fileName, TimeSpan expiration, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<bool> IsFileExistsAsync(string fileName, CancellationToken ct)
        {
            Keys.Add(fileName);
            FileExistenceChecks++;
            return Task.FromResult(FileExists);
        }

        public IAsyncEnumerable<string> List(string? prefix, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> UploadFileAsync(string fileName, string contentType, byte[] data, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<S3Upload> UploadFileAsync(string fileName, string contentType, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
