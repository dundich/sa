using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using System.Text;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class PostgresFileStorageTests(PostgresFileStorageTests.Fixture fixture)
    : IClassFixture<PostgresFileStorageTests.Fixture>
{
    private const string DataContent = "Hello, World!";

    public class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("files") { }
    }

    private IFileStorage Sub => fixture.Sub;

    [Fact]
    public async Task SeekPlans_UseCollatedTenantIndexesOnRepresentativeData()
    {
        var ct = fixture.CancellationToken;
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(ct);
        await using var setup = connection.CreateCommand();
        setup.CommandText = """
            CREATE TEMP TABLE browse_plan AS
              SELECT 42 AS tenant_id, CASE WHEN n % 2 = 0 THEN 'reports' ELSE 'other' END AS parent_path,
                     ('reports/' || n || '.txt') COLLATE "C" AS path FROM generate_series(1, 20000) n;
            CREATE UNIQUE INDEX browse_path ON browse_plan(tenant_id, path);
            CREATE INDEX browse_parent ON browse_plan(tenant_id, parent_path, path);
            ANALYZE browse_plan;
            """;
        await setup.ExecuteNonQueryAsync(ct);
        foreach (var column in new[] { "path", "parent" })
        {
            await using var cmd = connection.CreateCommand();
            string criterion = column == "path" ? "path = 'reports/123.txt'" : "parent_path = 'reports' AND path > 'reports/123.txt'";
            cmd.CommandText = $"""
                EXPLAIN (ANALYZE, BUFFERS) SELECT path FROM browse_plan
                WHERE tenant_id = 42 AND {criterion} ORDER BY path LIMIT 25
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var plan = new StringBuilder();
            while (await reader.ReadAsync(ct)) plan.AppendLine(reader.GetString(0));
            Assert.Contains($"browse_{column}", plan.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TransferAndRange_PreserveExactBytes()
    {
        var ct = fixture.CancellationToken;
        using var root = new ServiceCollection().AddSingleton(Sub).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        var basket = storage.GetBasket(Sub.Basket).ForTenant(621);
        var source = basket.File("native/source.bin");
        var target = basket.File("native/sub/target.bin");
        using var data = new MemoryStream([1, 2, 3, 4]);
        var uploaded = await source.UploadAsync(data, ct);
        var copy = await source.CopyToAsync(target, new TransferOptions(), ct);
        Assert.NotNull(copy.Destination);
        Assert.Equal(4, copy.BytesTransferred);
        using var output = new MemoryStream();
        await storage.DownloadRangeAsync(copy.Destination.Id, 1, 2, output, ct);
        await source.DownloadRangeAsync(3, 10, output, ct);
        Assert.Equal(new byte[] { 2, 3, 4 }, output.ToArray());
        var strict = new TransferOptions { RequireUnchangedSource = true };
        var skipped = await source.MoveToAsync(target, strict with { ConflictPolicy = ConflictPolicy.Skip }, ct);
        Assert.True(skipped.Skipped);
        Assert.True(await storage.ExistsAsync(uploaded.Id, ct));
        var moved = await source.MoveToAsync(basket.File("native/moved.bin"), strict, ct);
        Assert.True(moved.SourceDeleted);
        Assert.False(await storage.ExistsAsync(uploaded.Id, ct));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await storage.ReadAllBytesAsync(TestValue.Required(moved.Destination).Id, 4, ct));
    }

    [Fact]
    public async Task UploadFileAsync()
    {
        // Arrange
        var input = new UploadFileInput { FileName = "test.txt", TenantId = 1 };
        using MemoryStream fileContent = await CreateStream(fixture.CancellationToken);


        // Act
        var result = await Sub.UploadAsync(input, fileContent, fixture.CancellationToken);

        // Assert
        Assert.NotNull(result);
        Assert.NotEmpty(result.Id.ToString());
        Assert.StartsWith("pg://share/1/", result.Id.ToString());

        object? v = await fixture.DataSource.ExecuteScalarAsync("SELECT COUNT(*) FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", result.Id.FileName)), fixture.CancellationToken);
        var count = Assert.IsType<long>(v);

        Assert.Equal(1, count);


        Assert.True(Sub.CanProcess(result.Id.ToString()));

        var meta = await Sub.GetMetadataAsync(result.Id.ToString(), fixture.CancellationToken);
        Assert.NotNull(meta);
        Assert.Equal("test.txt", meta.FileName);
        Assert.Equal(1, meta.TenantId);
        Assert.Equal(StorageNaming.DefaultBasket, meta.Basket);
        Assert.Equal("pg", meta.StorageType);
    }


    [Fact]
    public async Task DeleteFileAsync()
    {
        // Arrange
        using MemoryStream fileContent = await CreateStream(fixture.CancellationToken);
        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "test17.txt", TenantId = 17 }, fileContent, CancellationToken.None);

        // Act
        var result = await Sub.DeleteAsync(upload.Id.ToString(), CancellationToken.None);

        // Assert
        Assert.True(result);

        object? v = await fixture.DataSource
            .ExecuteScalarAsync("SELECT COUNT(*) FROM public.files WHERE path = @id",
                cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);
        var count = Assert.IsType<long>(v);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task DownloadFileAsync()
    {
        // Arrange
        using MemoryStream fileContent = await CreateStream(fixture.CancellationToken);

        var metadata = new UploadFileInput { FileName = "example.txt", TenantId = 123 };
        var upload = await Sub.UploadAsync(metadata, fileContent, CancellationToken.None);

        string? actual = null;

        // Act
        var result = await Sub.DownloadAsync(upload.Id.ToString(),
            async (s, t) => actual = await StreamToStringAsync(s), CancellationToken.None);

        // Assert
        Assert.True(result);

        Assert.Equal(DataContent, actual);
    }


    [Theory]
    [InlineData("pg://share/1/1773210911/a.txt", true)]
    [InlineData("pg://share/999/0/a.txt", true)]            // the tenant is not part of the claim
    [InlineData("s3://share/1/1773210911/a.txt", false)]    // another scheme
    [InlineData("pg://share2/1/1773210911/a.txt", false)]   // a sibling basket sharing the prefix
    [InlineData("pg://other/1/1773210911/a.txt", false)]    // another basket
    [InlineData("pg:/share/1/1773210911/a.txt", false)]     // broken scheme separator
    [InlineData("pg://share", false)]                       // no path segments
    [InlineData("", false)]
    [InlineData(null, false)]
    public void CanProcess_ClaimsOnlyItsOwnSchemeAndBasket(string? fileId, bool expected)
        => Assert.Equal(expected, Sub.CanProcess(fileId ?? TestValue.Null<string>()));

    [Fact]
    public async Task UploadAsync_FileNameWithNul_IsRejected()
    {
        // PostgreSQL text cannot hold a NUL byte, and the name reaches both the column and the ID.
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("x"));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Sub.UploadAsync(
                new UploadFileInput { FileName = "bad\0name.txt", TenantId = 1 },
                content, fixture.CancellationToken));

        // The guard lives in UploadAsync, so the argument it names is the method's own parameter
        // (`metadata`), not the FileName property that carries the bad value (CA2208).
        Assert.Equal("metadata", ex.ParamName);
    }

    [Fact]
    public async Task GetMetadataAsync()
    {
        using var fileContent = await CreateStream(fixture.CancellationToken);

        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "some/data.bin", TenantId = 7 },
            fileContent, fixture.CancellationToken);

        var metadata = await Sub.GetMetadataAsync(upload.Id.ToString(), CancellationToken.None);

        Assert.NotNull(metadata);
        Assert.Equal("share", metadata.Basket);
        Assert.Equal(7, metadata.TenantId);
        Assert.Equal("some/data.bin", metadata.FileName);
        Assert.Equal("pg", metadata.StorageType);
    }

    [Fact]
    public async Task GetMetadataAsync_ReturnsNull_ForAWellFormedIdThatHasNoRow()
    {
        // A parsable file ID is not a file. Answering with fabricated metadata used to make this
        // storage win the hybrid chain for files that were deleted or never uploaded.
        var metadata = await Sub.GetMetadataAsync(
            "pg://share/7/1773210911/missing.bin", CancellationToken.None);

        Assert.Null(metadata);
    }

    [Fact]
    public async Task DownloadAsync_MissingFile_ReturnsFalse()
    {
        bool called = false;

        var found = await Sub.DownloadAsync(
            "pg://share/7/1773210911/missing.bin",
            (_, _) => { called = true; return Task.CompletedTask; },
            CancellationToken.None);

        Assert.False(found);
        Assert.False(called);
    }

    [Fact]
    public async Task DeleteAsync_MissingFile_ReturnsFalse()
    {
        var deleted = await Sub.DeleteAsync(
            "pg://share/7/1773210911/missing.bin", CancellationToken.None);

        Assert.False(deleted);
    }

    [Fact]
    public async Task DownloadAsync_AwaitsAnAsynchronousConsumer()
    {
        // The reader callback used to be passed to a synchronous Action overload, i.e. it ran as
        // `async void`: DownloadAsync returned before the consumer finished, and a failure in the
        // callback was unobservable. The gate makes that deterministic — the consumer is parked
        // inside the callback while the operation must still be pending.
        using var fileContent = await CreateStream(fixture.CancellationToken);

        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "awaited.txt", TenantId = 31 },
            fileContent, fixture.CancellationToken);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        string? actual = null;
        bool completed = false;

        Task<bool> download = Sub.DownloadAsync(upload.Id.ToString(), async (s, ct) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(ct);
            actual = await new StreamReader(s, Encoding.UTF8).ReadToEndAsync(ct);
            completed = true;
        }, fixture.CancellationToken);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), fixture.CancellationToken);

        // The operation may not finish while the consumer it handed the stream to is still working.
        // The wait is bounded, not a sleep: with the old implementation the reader loop advanced and
        // the operation completed as soon as the row was consumed (well under the bound), so the
        // check below is deterministic rather than a snapshot of one instant.
        bool completedWhileTheConsumerWasStillParked = false;

        for (int i = 0; i < 50; i++)
        {
            if (download.IsCompleted)
            {
                completedWhileTheConsumerWasStillParked = true;
                break;
            }

            await Task.Delay(10, fixture.CancellationToken);
        }

        Assert.False(completedWhileTheConsumerWasStillParked);

        release.SetResult();

        Assert.True(await download.WaitAsync(TimeSpan.FromSeconds(30), fixture.CancellationToken));
        Assert.True(completed);
        Assert.Equal(DataContent, actual);
    }

    [Theory]
    [InlineData(13)]
    [InlineData(1048577)]
    public async Task UploadAsync_NonSeekableStream_StoresTheWholeContent(int length)
    {
        // A non-seekable stream is buffered first; the buffer used to be left at its end, and
        // Npgsql writes a Stream parameter from its current position — the row was stored empty
        // while `size` recorded the real length.
        byte[] payload = new byte[length];
        payload[0] = 17;
        payload[^1] = 42;

        await using var inner = new MemoryStream(payload);
        await using var nonSeekable = new NonSeekableStream(inner);

        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "nonseekable.txt", TenantId = 41 },
            nonSeekable, fixture.CancellationToken);

        long size = await fixture.DataSource.ExecuteScalarAsync<long>(
            "SELECT size FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);

        byte[] stored = await fixture.DataSource.ExecuteScalarAsync<byte[]>(
            "SELECT data FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);

        Assert.Equal(payload.Length, size);
        Assert.Equal(payload, stored);
    }

    [Fact]
    public async Task Upload2FileAsync()
    {
        // Arrange
        var metadata = new UploadFileInput { FileName = "test1.txt", TenantId = 1 };
        using MemoryStream first = await CreateStream(fixture.CancellationToken);
        using MemoryStream second = await CreateStream(fixture.CancellationToken);

        // The same ID from two concurrent uploads: one row, no error. Separate streams on purpose —
        // sharing one would race on the position the provider resets before inserting.
        var t1 = Sub.UploadAsync(metadata, first, fixture.CancellationToken);
        var t2 = Sub.UploadAsync(metadata, second, fixture.CancellationToken);

        await Task.WhenAll(t1, t2);

        var fileId1 = (await t1).Id.ToString();
        var fileId2 = (await t2).Id.ToString();

        Assert.Equal(fileId1, fileId2);

        long count = await fixture.DataSource.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", FileId.Parse(fileId1).FileName)), fixture.CancellationToken);

        Assert.Equal(1, count);
    }


    [Theory]
    [InlineData("./data/12345.wav")]
    public async Task UploadWavFileAsync(string filePath)
    {
        // Arrange
        var metadata = new UploadFileInput { FileName = filePath, TenantId = 1 };
        using var fileContent = File.OpenRead(filePath);

        var r = await Sub.UploadAsync(metadata, fileContent, fixture.CancellationToken);

        Assert.NotEmpty(r.Id.ToString());
    }


    // ---------- upload guards and normalisation ----------

    [Fact]
    public async Task UploadAsync_NullMetadata_ThrowsArgumentNullException()
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("x"));

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            Sub.UploadAsync(TestValue.Null<UploadFileInput>(), content, fixture.CancellationToken));
    }

    [Fact]
    public async Task UploadAsync_PreCancelledToken_Throws()
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("x"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Sub.UploadAsync(
                new UploadFileInput { FileName = "cancelled.txt", TenantId = 1 },
                content,
                cts.Token));
    }

    [Fact]
    public async Task UploadAsync_SeekableStreamAtAPosition_StoresOnlyTheRemainder()
    {
        // The caller's position is respected, like the filesystem provider does it: Npgsql writes a
        // Stream parameter from its current position, so `size` has to describe the same bytes.
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("HEADpayload"));
        content.Position = 4;

        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "remainder.bin", TenantId = 51 },
            content,
            fixture.CancellationToken);

        long size = await fixture.DataSource.ExecuteScalarAsync<long>(
            "SELECT size FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);

        byte[] stored = await fixture.DataSource.ExecuteScalarAsync<byte[]>(
            "SELECT data FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);

        Assert.Equal(7, size);
        Assert.Equal(Encoding.UTF8.GetBytes("payload"), stored);
    }

    [Fact]
    public async Task UploadAsync_SeekableStreamAtItsEnd_StoresAnEmptyFile()
    {
        // The other end of the "position is respected" rule: nothing remains to copy, so the row is
        // a zero-byte file — not a negative size, and not the whole stream.
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("consumed"));
        content.Position = content.Length;

        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "empty-remainder.bin", TenantId = 52 },
            content,
            fixture.CancellationToken);

        long size = await fixture.DataSource.ExecuteScalarAsync<long>(
            "SELECT size FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);

        Assert.Equal(0, size);
    }

    [Fact]
    public async Task UploadAsync_LeadingSeparators_AreNormalisedInTheRowAndTheId()
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("x"));

        var upload = await Sub.UploadAsync(
            new UploadFileInput { FileName = "/api/files/x.txt", TenantId = 61 },
            content,
            fixture.CancellationToken);

        Assert.EndsWith("/api/files/x.txt", upload.Id.ToString());

        string? rowName = await fixture.DataSource.ExecuteScalarAsync<string>(
            "SELECT path FROM public.files WHERE path = @id",
            cmd => cmd.Parameters.Add(new("id", upload.Id.FileName)), fixture.CancellationToken);

        Assert.Equal("api/files/x.txt", rowName);

        var metadata = await Sub.GetMetadataAsync(upload.Id.ToString(), fixture.CancellationToken);
        Assert.NotNull(metadata);
        Assert.Equal("api/files/x.txt", metadata.FileName);

        // The metadata name and the name inside the ID are the same string — a metadata row that
        // cannot be rebuilt into its own file ID is a trap for every caller.
        Assert.True(FileIdParser.TryParse(
            upload.Id.ToString(), FileIdFormat.WithoutTimestamp, out _, out _, out _, out string parsedName));
        Assert.Equal(metadata.FileName, parsedName);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("\\")]
    [InlineData("///")]
    public async Task UploadAsync_NameOfOnlySeparators_IsRejected(string fileName)
    {
        // Normalised away to nothing, the name would produce `pg://share/1/` — an ID this
        // storage claims through CanProcess but cannot parse back, i.e. a file nobody can read.
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("x"));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            Sub.UploadAsync(
                new UploadFileInput { FileName = fileName, TenantId = 1 },
                content,
                fixture.CancellationToken));

        Assert.Equal("metadata", ex.ParamName);
        Assert.Contains("separator", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StablePathPreservesCreatedTimeAndRejectsStaleVersions()
    {
        var ct = fixture.CancellationToken;
        using var content = new MemoryStream([1]);
        var input = new UploadFileInput { FileName = "1773210911/x.txt", TenantId = 56, MetadataJson = "{}" };
        var first = await Sub.UploadAsync(input, content, ct);
        Assert.Equal("pg://share/56/1773210911/x.txt", first.Id.ToString());
        var info = await Sub.GetMetadataAsync(first.Id.ToString(), ct);
        Assert.NotNull(info);
        Assert.NotNull(info.CreatedAt);
        Assert.Equal("{}", info.MetadataJson);
        content.Position = 0;
        var second = await Sub.UploadAsync(input with { IfMatch = info.ETag }, content, ct);
        Assert.Equal(first.Id, second.Id);
        var updated = await Sub.GetMetadataAsync(second.Id.ToString(), ct);
        Assert.NotNull(updated);
        Assert.Equal(info.CreatedAt, updated.CreatedAt);
        Assert.NotEqual(info.ETag, updated.ETag);
        using var root = new ServiceCollection().AddSingleton(Sub).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        await Assert.ThrowsAsync<IOException>(() => storage.DeleteAsync(first.Id, new DeleteOptions { IfMatch = TestValue.Required(info.ETag) }, ct));
        await storage.DeleteAsync(first.Id, new DeleteOptions { IfMatch = TestValue.Required(updated.ETag) }, ct);
    }

    private static async Task<MemoryStream> CreateStream(CancellationToken cancellationToken)
    {
        var fileContent = new MemoryStream();
        var writer = new StreamWriter(fileContent);
        await writer.WriteAsync(DataContent);
        await writer.FlushAsync(cancellationToken);

        // The storage reads a seekable stream from its current position — the writer leaves it at
        // the end, so the helper hands back a stream ready to be read from the start.
        fileContent.Position = 0;
        return fileContent;
    }


    public static async Task<string> StreamToStringAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed record Tenant(int TenantId) : ITenantContext;

    [Theory]
    [InlineData(TenantMode.MultiTenant)]
    [InlineData(TenantMode.StrictMultiTenant)]
    public async Task MoveFolder_PreservesNestedFileAndTenant(TenantMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new ServiceCollection()
            .AddSingleton<IFileStorage>(Sub)
            .AddScoped<ITenantContext>(_ => new Tenant(42))
            .AddSaHybridFileStorage(b => b.UseTenancy(mode)).BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var docs = mode == TenantMode.StrictMultiTenant
            ? storage.GetBasket(Sub.Basket)
            : storage.GetBasket(Sub.Basket).ForTenant(42);
        using var stream = new MemoryStream("abc"u8.ToArray());
        var source = await docs.UploadAsync("transfer/sub/test.txt", stream, ct);
        var file = docs.Folder("transfer").File("sub/test.txt");
        Assert.Equal(source.Id, await file.ResolveAsync(ct));
        Assert.True(await file.ExistsAsync(ct));
        var folder = docs.Folder("transfer");
        Assert.Empty(await folder.EnumerateFilesAsync(ct).ToListAsync(ct));
        Assert.Equal("sub", Assert.Single(await folder.EnumerateFoldersAsync(ct).ToListAsync(ct)).Name);
        var match = Assert.Single(await folder.SearchStreamAsync("*.txt", ct).ToListAsync(ct));
        Assert.Equal(source.Id, match.FileId);
        Assert.Equal(3, match.Length);
        Assert.Equal(source.Id, Assert.Single(await folder.SearchStreamAsync("*", ct).ToListAsync(ct)).FileId);
        var another = await docs.UploadAsync("transfer/sub/extra.txt", Stream.Null, ct);
        var query = new FolderQuery { View = FolderView.RecursiveFiles, PageSize = 1, IncludeTotalCount = true };
        var pages = await folder.EnumeratePagesAsync(query, ct).ToListAsync(ct);
        Assert.Equal(2, pages.Count);
        Assert.Equal(2, pages[0].TotalCount);
        Assert.Single(await folder.EnumerateFoldersAsync(ct).ToListAsync(ct));
        Assert.Equal(1, pages[0].NextOffset);
        Assert.Null(pages[1].NextOffset);
        Assert.Equal(source.Id, Assert.Single(await folder.SearchStreamAsync(query with { MinBytes = 1 }, ct).ToListAsync(ct)).FileId);
        await storage.DeleteAsync(another.Id, ct);
        var moved = await docs.Folder("transfer").MoveToAsync(docs.Folder("target"), ct);
        moved.ThrowIfHasErrors();
        var copy = Assert.Single(moved.Succeeded);
        Assert.Equal("target/sub/test.txt", copy.Id.FileName);
        Assert.Equal(42, copy.Id.TenantId);
        Assert.False(await storage.ExistsAsync(source.Id, ct));
        Assert.Equal("abc", await storage.ReadAllTextAsync(copy.Id, 3, ct));
        Assert.False(await file.ExistsAsync(ct));
        await docs.File(copy.Id.FileName).DeleteAsync(ct);
    }
}
