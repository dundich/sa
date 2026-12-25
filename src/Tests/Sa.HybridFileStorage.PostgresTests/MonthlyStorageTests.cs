using Microsoft.Extensions.DependencyInjection;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class MonthlyStorageTests(MonthlyStorageTests.Fixture fixture) : IClassFixture<MonthlyStorageTests.Fixture>
{
    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("monthly") { }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 31, 23, 59, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Policy : IStorageAuthorization, IStorageAudit
    {
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(true);
        public void Record(StorageAuditEvent entry) { }
    }

    [Theory]
    [InlineData(FilePartitionMode.TenantByWriteTime)]
    [InlineData(FilePartitionMode.TenantByExpiration)]
    public async Task ReplacesOnePayloadAcrossPeriodsAndCleansOnlyEmptyMonths(FilePartitionMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var table = $"monthly_{(int)mode}";
        var options = new PostgresFileStorageOptions { TableName = table, PartitionMode = mode };
        var pg = new PostgresFileStorage(fixture.DataSource, options, clock);
        var input = new UploadFileInput { TenantId = 42, FileName = "a.txt", ExpiresAt = clock.Now.AddSeconds(50) };
        using var first = new MemoryStream([1]);
        var old = await pg.UploadAsync(input, first, ct);
        var info = await pg.GetMetadataAsync(old.Id.ToString(), ct);
        clock.Now = clock.Now.AddMinutes(2);
        using var second = new MemoryStream([2, 3]);
        var update = input with { IfMatch = TestValue.Required(info).ETag, ExpiresAt = clock.Now.AddDays(40) };
        var fresh = await pg.UploadAsync(update, second, ct);
        Assert.Equal(old.Id, fresh.Id);
        Assert.Equal("pg://share/42/a.txt", fresh.Id.ToString());
        second.Position = 0;
        await Assert.ThrowsAsync<IOException>(() => pg.UploadAsync(update, second, ct));
        Assert.Equal(1, await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {table}__data", cancellationToken: ct));
        var month = mode == FilePartitionMode.TenantByWriteTime ? 1 : 2;
        Assert.Equal(month, await fixture.DataSource.ExecuteScalarTypedAsync<int>($"SELECT extract(month from data_period)::int FROM {table}", cancellationToken: ct));
        using var permanent = new MemoryStream([7]);
        await pg.UploadAsync(input with { FileName = "keep.txt", NeverExpire = true, ExpiresAt = null }, permanent, ct);
        using var worker = new ExpiryWorker(fixture.DataSource, options, clock, null);
        Assert.Equal(0, await worker.SweepAsync(ct));
        Assert.Equal(0, await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM __sa_file_periods WHERE root::regclass='{table}'::regclass AND period='2026-12-01'", cancellationToken: ct));
        clock.Now = clock.Now.AddMonths(3);
        Assert.Equal(1, await worker.SweepAsync(ct));
        Assert.Null(await pg.GetMetadataAsync(old.Id.ToString(), ct));
        Assert.Equal(1, await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {table}__data", cancellationToken: ct));
        await using var result = new MemoryStream();
        await pg.DownloadAsync("pg://share/42/keep.txt", (stream, token) => stream.CopyToAsync(result, token), ct);
        Assert.Equal(new byte[] { 7 }, result.ToArray());
    }

    [Theory]
    [InlineData(FilePartitionMode.TenantByWriteTime)]
    [InlineData(FilePartitionMode.TenantByExpiration)]
    public async Task AccessTransfersAndConflictsAreAtomic(FilePartitionMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var table = $"transfer_{(int)mode}";
        var options = new PostgresFileStorageOptions { TableName = table, PartitionMode = mode, ExpireDays = 1 };
        var pg = new PostgresFileStorage(fixture.DataSource, options, clock);
        var policy = new Policy();
        await using var root = new ServiceCollection().AddSingleton<IFileStorage>(pg)
            .AddSingleton<IStorageAuthorization>(policy).AddSingleton<IStorageAudit>(policy)
            .AddSaHybridFileStorage(b => b.EnableAccess()).BuildServiceProvider();
        using var data = new MemoryStream([1, 2, 3]);
        var file = await pg.UploadAsync(new UploadFileInput { TenantId = 42, FileName = "x.pdf" }, data, ct);
        var factory = root.GetRequiredService<IStorageAccessFactory>();
        await using var access = await factory.CreateAsync(new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Write), ct);
        await access.CopyToTenantAsync(file.Id, 100, "share", ct);
        clock.Now = clock.Now.AddMonths(1);
        await using var limited = await factory.CreateAsync(new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, CreateOnly), ct);
        await Assert.ThrowsAsync<IOException>(() => limited.MoveToTenantAsync(file.Id, 100, "share", ct));
        Assert.NotNull(await pg.GetMetadataAsync(file.Id.ToString(), ct));
        var move = await access.MoveToTenantAsync(file.Id, 100, "share", ct);
        Assert.Null(await pg.GetMetadataAsync(file.Id.ToString(), ct));
        Assert.Equal(1, await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {table}__data", cancellationToken: ct));
        using var output = new MemoryStream();
        await root.GetRequiredService<IHybridFileStorage>().DownloadRangeAsync(move.Destination.Id, 1, 2, output, ct);
        Assert.Equal(new byte[] { 2, 3 }, output.ToArray());
        Assert.Equal(new StorageAccessUsage(6, 6, 2, null), access.Usage);
    }

    [Theory]
    [InlineData(FilePartitionMode.TenantByWriteTime)]
    [InlineData(FilePartitionMode.TenantByExpiration)]
    public async Task ConcurrentProvidersCreateOneFileAndRejectLayoutChange(FilePartitionMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var table = $"race_{(int)mode}";
        var options = new PostgresFileStorageOptions { TableName = table, PartitionMode = mode, ExpireDays = 1 };
        var clock = new Clock();
        var input = new UploadFileInput { TenantId = 42, FileName = "same", Mode = FileWriteMode.CreateNew };
        async Task<bool> WriteAsync(int month)
        {
            var pg = new PostgresFileStorage(fixture.DataSource, options, new Clock { Now = clock.Now.AddMonths(month) });
            using var stream = new MemoryStream([(byte)month]);
            try
            {
                await pg.UploadAsync(input, stream, ct);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(WriteAsync));
        Assert.Single(results, x => x);
        Assert.Equal(1, await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {table}__data", cancellationToken: ct));
        var wrong = new PostgresFileStorage(fixture.DataSource, options with { PartitionMode = FilePartitionMode.TenantOnly });
        using var data = new MemoryStream([0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrong.UploadAsync(input, data, ct));
    }

    [Fact]
    public void MonthlyLayoutsReserveBothNamesAndRequireTenantPartitioning()
    {
        var options = new PostgresFileStorageOptions { TableName = "files" };
        Assert.Equal(FilePartitionMode.TenantOnly, options.PartitionMode);
        options.PartitionMode = FilePartitionMode.TenantByWriteTime;
        var validator = new PostgresFileStorageOptionsValidator(new PostgresFileStorageTableRegistry());
        Assert.True(validator.Validate("first", options).Succeeded);
        Assert.True(validator.Validate("second", options with { TableName = "files__data" }).Failed);
        Assert.Throws<ArgumentException>(() => (options with { PartitionByTenant = false }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { TableName = new string('a', 60) }).Validate());
    }

    [Fact(Explicit = true)]
    public async Task CompareLayouts()
    {
        var ct = TestContext.Current.CancellationToken;
        const int paths = 990;
        var payload = new byte[1024];
        new Random(42).NextBytes(payload);
        foreach (var mode in Enum.GetValues<FilePartitionMode>())
        {
            var clock = new Clock();
            var table = $"load_{(int)mode}";
            var options = new PostgresFileStorageOptions { TableName = table, PartitionMode = mode, ExpireDays = 30 };
            var pg = new PostgresFileStorage(fixture.DataSource, options, clock);
            var ids = new string[paths];
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int pass = 0; pass < 2; pass++)
            {
                timer.Restart();
                for (int i = 0; i < paths; i++)
                {
                    using var data = new MemoryStream(payload);
                    var result = await pg.UploadAsync(new UploadFileInput
                    {
                        TenantId = i % 2 == 0 ? 1 : 2 + i / 2 % 98,
                        FileName = $"reports/{i}.bin",
                        NeverExpire = i % 5 == 0
                    }, data, ct);
                    if (pass == 0)
                    {
                        ids[i] = result.Id.ToString();
                    }
                    else
                    {
                        Assert.Equal(ids[i], result.Id.ToString());
                    }
                }
                TestValue.Required(TestContext.Current.TestOutputHelper).WriteLine($"{mode} pass {pass} {timer.ElapsedMilliseconds} ms");
                clock.Now = clock.Now.AddMonths(1);
            }
            timer.Restart();
            foreach (string id in ids)
                await pg.DownloadAsync(id, (stream, token) => stream.CopyToAsync(Stream.Null, token), ct);
            TestValue.Required(TestContext.Current.TestOutputHelper).WriteLine($"{mode} download {timer.ElapsedMilliseconds} ms");
            string contents = options.Split ? table + "__data" : table;
            Assert.Equal(paths, await fixture.DataSource.ExecuteScalarTypedAsync<long>($"SELECT count(*) FROM {contents}", cancellationToken: ct));
        }
    }
}
