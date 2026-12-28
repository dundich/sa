using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using Sa.HybridFileStorage.Providers;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class IndexedStorageTests(IndexedStorageTests.Fixture fixture) : IClassFixture<IndexedStorageTests.Fixture>
{
    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("indexed_fixture", o => o.PartitionMode = FilePartitionMode.Indexed) { }
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2028, 2, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static PostgresFileStorageOptions Settings(string table) => new()
    {
        TableName = table,
        PartitionMode = FilePartitionMode.Indexed,
        DataRetention = new() { Days = 1 },
        MetadataRetention = new() { Months = 36 },
        CleanupBatchSize = 2
    };

    private async Task<long> CountAsync(string table)
        => await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {table}", cancellationToken: TestToken);

    private static async Task<StorageResult> PutAsync(IFileStorage pg, UploadFileInput input, byte value)
    {
        using var data = new MemoryStream([value]);
        return await pg.UploadAsync(input, data, TestToken);
    }

    [Theory]
    [InlineData(0, FilePartitionPeriod.Day, FilePartitionPeriod.Month)]
    [InlineData(16, FilePartitionPeriod.Month, FilePartitionPeriod.Day)]
    [InlineData(0, FilePartitionPeriod.None, FilePartitionPeriod.None)]
    public async Task IndependentExpiryAndPermanentFiles(int hash, FilePartitionPeriod bytes, FilePartitionPeriod meta)
    {
        var clock = new Clock();
        var table = $"independent_{(int)bytes}";
        var settings = Settings(table) with { IndexPartitions = hash, DataPartition = bytes, MetadataPartition = meta };
        settings.Validate();
        var pg = new PostgresFileStorage(fixture.DataSource, settings, clock);
        await using var sp = new ServiceCollection().AddSingleton<IFileStorage>(pg).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = sp.GetRequiredService<IHybridFileStorage>();
        var ct = TestToken;
        var input = new UploadFileInput { TenantId = 42, FileName = "a.bin", MetadataJson = "{\"test\": 1}" };
        var first = await PutAsync(pg, input, 1);
        var other = await PutAsync(pg, input with { TenantId = 43 }, 2);
        var forever = await PutAsync(pg, input with { TenantId = 44, NeverExpire = true }, 3);
        var locator = Assert.IsType<FileLocator>(first.Locator);
        var hints = new DownloadOptions { Locator = locator };
        Assert.Null(forever.MetadataExpiresAt);
        Assert.Equal(clock.Now.AddDays(1), first.ExpiresAt);
        Assert.Equal(clock.Now.AddMonths(36), first.MetadataExpiresAt);
        var info = await storage.GetInfoAsync(first.Id, ct);
        Assert.Equal(locator, info.Locator);
        var fast = (IFileLocatorSource)pg;
        Assert.Equal(locator, (await fast.TryGetMetadataAsync(first.Id, locator, ct))?.Locator);
        Assert.Null(await fast.TryGetMetadataAsync(other.Id, locator, ct));
        Assert.Equal(other.Locator, (await storage.GetInfoAsync(other.Id, hints, ct)).Locator);
        Assert.False(await fast.TryDownloadAsync(other.Id, locator, (_, _) => throw new InvalidOperationException(), ct));
        Assert.Equal(first.MetadataExpiresAt, info.MetadataExpiresAt);
        Assert.Equal(input.MetadataJson, info.MetadataJson);
        Assert.False(info.IsExpired);
        using var output = new MemoryStream();
        await storage.DownloadToAsync(first.Id, hints, output, ct);
        await storage.DownloadToAsync(other.Id, hints, output, ct);
        await storage.DownloadToAsync(first.Id, new DownloadOptions(), output, ct);
        Assert.Equal(new byte[] { 1, 2, 1 }, output.ToArray());
        if (bytes != FilePartitionPeriod.None)
        {
            Assert.Equal(2, await CountAsync($"pg_inherits WHERE inhparent='{table}_data'::regclass"));
            Assert.Equal(2, await CountAsync($"pg_inherits WHERE inhparent='{table}_meta'::regclass"));
        }
        Assert.Equal(hash, await CountAsync($"pg_inherits WHERE inhparent='{table}_index'::regclass"));
        using var worker = new ExpiryWorker(fixture.DataSource, settings, clock, null);
        clock.Now = first.ExpiresAt!.Value;
        Assert.False(await storage.TryDownloadToAsync(first.Id, hints, Stream.Null, ct));
        Assert.False(await storage.ExistsAsync(first.Id, ct));
        await worker.SweepAsync(ct);
        if (bytes != FilePartitionPeriod.None) Assert.Equal(3, await CountAsync(table + "_data"));
        clock.Now = clock.Now.AddMonths(1);
        await worker.SweepAsync(ct);
        Assert.Equal(1, await CountAsync(table + "_data"));
        Assert.Equal(3, await CountAsync(table + "_meta"));
        Assert.True((await storage.GetInfoAsync(first.Id, ct)).IsExpired);
        var ex = await Assert.ThrowsAsync<FileExpiredException>(() => storage.DownloadToAsync(first.Id, hints, Stream.Null, ct));
        Assert.Equal(first.ExpiresAt, ex.ExpiresAt);
        await Assert.ThrowsAsync<FileExpiredException>(() => storage.DownloadToAsync(first.Id, Stream.Null, ct));
        clock.Now = first.MetadataExpiresAt!.Value;
        Assert.Null(await storage.TryGetInfoAsync(first.Id, ct));
        clock.Now = clock.Now.AddMonths(1);
        await worker.SweepAsync(ct);
        Assert.Equal(1, await CountAsync(table + "_meta"));
        Assert.Equal(1, await CountAsync(table + "_index"));
        Assert.Equal(new byte[] { 3 }, await storage.ReadAllBytesAsync(forever.Id, 10, ct));
        await storage.DeleteAsync(forever.Id, ct);
        Assert.Equal(0, await CountAsync(table + "_data"));
        Assert.Equal(0, await CountAsync(table + "_meta"));
    }

    [Fact]
    public async Task OverwriteAndCleanupRespectVersionAndSkipLockedKeys()
    {
        var clock = new Clock();
        var ct = TestToken;
        var settings = Settings("race_files") with { IndexPartitions = 16, MetadataRetention = null };
        var pg = new PostgresFileStorage(fixture.DataSource, settings, clock);
        var input = new UploadFileInput { TenantId = 42, FileName = "same" };
        var first = await PutAsync(pg, input, 0);
        var old = Assert.IsType<FileMetadata>(await pg.GetMetadataAsync(first.Id.ToString(), ct));
        clock.Now = clock.Now.AddHours(18);
        var writes = Enumerable.Range(1, 8).Select(i => PutAsync(pg, input, (byte)i));
        var results = await Task.WhenAll(writes);
        var latest = Assert.IsType<FileMetadata>(await pg.GetMetadataAsync(first.Id.ToString(), ct));
        Assert.Equal(old.CreatedAt, latest.CreatedAt);
        Assert.NotEqual(old.ETag, latest.ETag);
        Assert.Contains(results, r => r.Locator == latest.Locator);
        await Assert.ThrowsAsync<IOException>(() => PutAsync(pg, input with { IfMatch = old.ETag }, 9));
        Assert.Equal(1, await CountAsync("race_files_index"));
        Assert.Equal(1, await CountAsync("race_files_data"));
        Assert.Equal(1, await CountAsync("race_files_meta"));
        using var worker = new ExpiryWorker(fixture.DataSource, settings, clock, null);
        clock.Now = clock.Now.AddHours(13);
        await worker.SweepAsync(ct);
        Assert.Equal(1, await CountAsync("race_files_data"));
        await using var sp = new ServiceCollection().AddSingleton<IFileStorage>(pg).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = sp.GetRequiredService<IHybridFileStorage>();
        using var output = new MemoryStream();
        await storage.DownloadToAsync(first.Id, new DownloadOptions { Locator = old.Locator }, output, ct);
        Assert.Equal(Array.FindIndex(results, r => r.Locator == latest.Locator) + 1, output.ToArray().Single());
        clock.Now = clock.Now.AddDays(1);
        await using (var tx = await fixture.DataSource.BeginTransactionAsync(ct))
        {
            await using var cmd = new Npgsql.NpgsqlCommand("SELECT version FROM race_files_index FOR UPDATE", tx.Connection, tx.Transaction);
            await cmd.ExecuteNonQueryAsync(ct);
            Assert.Equal(0, await worker.SweepAsync(ct));
            Assert.Equal(1, await CountAsync("race_files_index"));
            await tx.CommitAsync(ct);
        }
        var fresh = await PutAsync(pg, input, 10);
        Assert.Equal(0, await worker.SweepAsync(ct));
        Assert.Equal(new byte[] { 10 }, await storage.ReadAllBytesAsync(fresh.Id, 10, ct));
        clock.Now = clock.Now.AddDays(2);
        Assert.Equal(1, await worker.SweepAsync(ct));
        await Assert.ThrowsAsync<IOException>(() => PutAsync(pg, input with { IfMatch = latest.ETag }, 11));
        Assert.Equal(0, await CountAsync("race_files_index"));
    }

    [Fact]
    public async Task RenameAndCopyBetweenBasketsUseDestinationRetention()
    {
        var clock = new Clock();
        var ct = TestToken;
        var settings = Settings("source_files") with { IndexPartitions = 16 };
        var archive = Settings("archive_files") with
        {
            Basket = "archive",
            DataRetention = new() { Months = 3 },
            MetadataRetention = new(),
            DataPartition = FilePartitionPeriod.Month
        };
        var source = new PostgresFileStorage(fixture.DataSource, settings, clock);
        var dest = new PostgresFileStorage(fixture.DataSource, archive, clock);
        await using var sp = new ServiceCollection().AddSingleton<IFileStorage>(source)
            .AddSingleton<IFileStorage>(dest).AddSaHybridFileStorage().BuildServiceProvider();
        var storage = sp.GetRequiredService<IHybridFileStorage>();
        var basket = storage.GetBasket("share").ForTenant(42);
        var other = storage.GetBasket("archive").ForTenant(42);
        var file = basket.File("folder/a.bin");
        using var payload = new MemoryStream([1, 2, 3]);
        var write = await file.UploadAsync(payload, ct);
        var renamed = basket.File("folder/renamed.txt");
        var move = await file.MoveToAsync(renamed, ct);
        Assert.Equal(write.Locator, move.Destination.Locator);
        Assert.False(await file.ExistsAsync(ct));
        Assert.Equal(move.Destination.Id, Assert.Single(await basket.ListAsync("folder", ct).ToListAsync(ct)));
        var copied = await renamed.CopyToAsync(other.File("copy"), ct);
        Assert.Equal(clock.Now.AddMonths(3), copied.ExpiresAt);
        Assert.Null(copied.MetadataExpiresAt);
        Assert.Equal("202805", copied.Locator?.DataPartition);
        Assert.Equal("infinity", copied.Locator?.MetadataPartition);
        using var output = new MemoryStream();
        await storage.DownloadRangeAsync(copied.Id, 1, 2, output, ct);
        Assert.Equal(new byte[] { 2, 3 }, output.ToArray());
        var moved = await renamed.MoveToAsync(other.File("moved"), ct);
        Assert.Equal(new byte[] { 1, 2, 3 }, await storage.ReadAllBytesAsync(moved.Destination.Id, 10, ct));
        Assert.Equal(0, await CountAsync("source_files_index"));
        Assert.Equal(0, await CountAsync("source_files_meta"));
        Assert.Equal(0, await CountAsync("source_files_data"));
        Assert.Equal(2, await CountAsync("archive_files_data"));
    }

    [Fact]
    public async Task ReopenAndRecreateWithoutWaitingForCatalogSweep()
    {
        var clock = new Clock();
        var ct = TestToken;
        var settings = Settings("restart_files") with { MetadataRetention = null };
        var first = new PostgresFileStorage(fixture.DataSource, settings, clock);
        var input = new UploadFileInput { FileName = "a.bin", TenantId = 12 };
        var saved = await PutAsync(first, input, 1);
        var id = saved.Id.ToString();
        var info = Assert.IsType<FileMetadata>(await first.GetMetadataAsync(id, ct));
        var restart = new PostgresFileStorage(fixture.DataSource, settings, clock);
        var create = input with { Mode = FileWriteMode.CreateNew };
        await Assert.ThrowsAnyAsync<IOException>(() => PutAsync(restart, create, 2));
        clock.Now = clock.Now.AddDays(1);
        Assert.Null(await restart.GetMetadataAsync(id, ct));
        await Assert.ThrowsAsync<IOException>(() => PutAsync(restart, input with { IfMatch = info.ETag }, 3));
        await PutAsync(restart, create, 4);
        Assert.Equal(1, await CountAsync("restart_files_data"));
        var conflicting = new PostgresFileStorage(fixture.DataSource, settings with { DataPartition = FilePartitionPeriod.Month }, clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PutAsync(conflicting, input, 5));
        Assert.Equal(1, await CountAsync("restart_files_index"));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            ((ITenantPartitions)restart).ChangeAsync(12, TenantStorageOperation.Detach, ct));
    }

    [Fact]
    public void ValidateRetentionAndReserveAllNames()
    {
        var options = Settings("files");
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { IndexPartitions = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (options with { DataRetention = new() { Days = -1 } }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { MetadataRetention = new() { Days = 1, Months = 1 } }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { ExpireDays = 1 }).Validate());
        var copy = new PostgresFileStorageOptions();
        options.CopyTo(copy);
        Assert.Equal(options, copy);
        Assert.NotSame(options.DataRetention, copy.DataRetention);
        var registry = new PostgresFileStorageTableRegistry();
        Assert.Null(registry.Claim("first", options.TableName, options.PartitionMode));
        foreach (string name in new[] { "files_data", "files_meta", "files_index" })
            Assert.NotNull(registry.Claim("second", name));
    }

    [Fact]
    public async Task NativeCreateNewReusesExpiredPathAndPreservesCurrentDestination()
    {
        var clock = new Clock();
        var ct = TestToken;
        var settings = Settings("target_indexed") with { MetadataRetention = null };
        var target = new PostgresFileStorage(fixture.DataSource, settings, clock);
        var source = new PostgresFileStorage(fixture.DataSource,
            new PostgresFileStorageOptions { TableName = "source_inline", Basket = "inline" }, clock);
        var input = new UploadFileInput { FileName = "file", TenantId = 42 };
        var saved = await PutAsync(source, input, 11);
        var metadata = Assert.IsType<FileMetadata>(await source.GetMetadataAsync(saved.Id.ToString(), ct));
        var existing = await PutAsync(target, input, 12);
        var create = input with { Mode = FileWriteMode.CreateNew };
        var transfer = (INativeTransfer)source;
        await Assert.ThrowsAnyAsync<IOException>(() => transfer.TryTransferAsync(saved.Id, target, create, metadata, false, ct));
        Assert.Equal(existing.Locator, (await target.GetMetadataAsync(existing.Id.ToString(), ct))?.Locator);
        clock.Now = clock.Now.AddHours(25);
        var copy = await transfer.TryTransferAsync(saved.Id, target, create, metadata, false, ct);
        Assert.NotNull(copy);
        Assert.NotEqual(existing.Locator, copy.Locator);
        Assert.Equal(1, await CountAsync("target_indexed_data"));
        var info = Assert.IsType<FileMetadata>(await target.GetMetadataAsync(copy.Id.ToString(), ct));
        var moved = await ((INativeTransfer)target).TryTransferAsync(copy.Id, source, input, info, true, ct);
        Assert.NotNull(moved);
        Assert.Null(moved.Locator);
        Assert.Equal(0, await CountAsync("target_indexed_index"));
    }
}
