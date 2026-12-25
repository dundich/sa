using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using System.Collections.Concurrent;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed class AtomicAccessTransferTests(AtomicAccessTransferTests.Fixture fixture) : IClassFixture<AtomicAccessTransferTests.Fixture>
{
    public sealed class Fixture : PostgresFileStorageFixture
    {
        public Fixture() : base("access_files") { }
    }

    private sealed record Context(int TenantId) : ITenantContext;

    private sealed class Policy : IStorageAudit, IStorageAuthorization
    {
        public ConcurrentQueue<StorageAuditEvent> Events { get; } = new();
        public void Record(StorageAuditEvent entry) => Events.Enqueue(entry);
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(rule.TenantId is 42 or 100);
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public void AdvanceWithoutTimer() => Interlocked.Add(ref _ticks, TimeSpan.FromMinutes(10).Ticks);
    }

    private readonly Clock _clock = new();
    private readonly Policy _policy = new();
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private ServiceProvider Create(IPgDataSource? archive = null)
        => new ServiceCollection()
            .AddSingleton<TimeProvider>(_clock)
            .AddSingleton(fixture.Sub)
            .AddSingleton<IFileStorage>(new PostgresFileStorage(archive ?? fixture.DataSource, new PostgresFileStorageOptions
            {
                Basket = "archive",
                TableName = "access_archive"
            }))
            .AddSingleton<IStorageAuthorization>(_policy)
            .AddSingleton<IStorageAudit>(_policy)
            .AddScoped<ITenantContext>(_ => new Context(42))
            .AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant).EnableAccess())
            .BuildServiceProvider(validateScopes: true);

    private async Task<FileId> PutAsync(string path, int tenant = 42, byte data = 1)
    {
        using var stream = new MemoryStream([data, 2, 3]);
        var write = await fixture.Sub.UploadAsync(new UploadFileInput
        {
            TenantId = tenant,
            FileName = path,
            MetadataJson = "{}"
        }, stream, TestToken);
        return FileId.Parse(write.Id.ToString());
    }

    [Fact]
    public async Task ByIdChecksBothSidesAndChargesOneOperation()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IHybridFileStorage>();
        var id = await PutAsync("reports/a.pdf");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest()
                .ForTenant(42, Read | Delete, "share", "reports", [".pdf"], 3)
                .ForTenant(100, Write, "share", "reports", [".pdf"], 3)
                .WithLimits(3, 1), TestToken);
        var moved = await access.MoveToTenantAsync(id, 100, "share", TestToken);
        Assert.True(moved.SourceDeleted);
        Assert.Equal("pg://share/100/reports/a.pdf", moved.Destination.Id.ToString());
        Assert.False(await storage.ExistsAsync(id, TestToken));
        Assert.Equal("{}", (await fixture.Sub.GetMetadataAsync(moved.Destination.Id.ToString(), TestToken))?.MetadataJson);
        Assert.Equal(new StorageAccessUsage(3, 3, 1, null), access.Usage);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => storage.ExistsAsync(moved.Destination.Id, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.MoveToTenantAsync(id, 100, "share", TestToken));
        Assert.Contains(_policy.Events, e => e is { Operation: "move", TenantId: 42, Outcome: StorageAuditOutcome.Succeeded });
        Assert.Contains(_policy.Events, e => e is { Operation: "upload", TenantId: 100, Outcome: StorageAuditOutcome.Succeeded });
    }

    [Fact]
    public async Task ConflictRollsBackDeleteAndReleasesReadReservation()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var id = await PutAsync("conflict/a.pdf");
        var target = await PutAsync(id.FileName, 100, 9);
        var before = await fixture.Sub.GetMetadataAsync(target.ToString(), TestToken);
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, CreateOnly).WithLimits(3, 2), TestToken);
        await Assert.ThrowsAsync<IOException>(() => access.MoveToTenantAsync(id, 100, "share", TestToken));
        Assert.Equal(new StorageAccessUsage(0, 0, 1, null), access.Usage);
        Assert.NotNull(await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken));
        Assert.Equal(TestValue.Required(before).ETag, (await fixture.Sub.GetMetadataAsync(target.ToString(), TestToken))?.ETag);
        var next = await access.MoveToTenantAsync(id, 100, "archive", TestToken);
        Assert.True(next.SourceDeleted);
        Assert.Equal("pg://archive/100/conflict/a.pdf", next.Destination.Id.ToString());
        Assert.Equal(new StorageAccessUsage(3, 3, 2, null), access.Usage);
    }

    [Fact]
    public async Task SkippedSourceDeleteCannotPublishTheDestination()
    {
        var id = await PutAsync("blocked/a.pdf");
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE FUNCTION veto_move() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RETURN NULL; END $$;
            CREATE TRIGGER veto BEFORE DELETE ON access_files
            FOR EACH ROW WHEN (OLD.path='blocked/a.pdf') EXECUTE FUNCTION veto_move()
            """;
        await command.ExecuteNonQueryAsync(TestToken);
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Write), TestToken);
        await Assert.ThrowsAsync<IOException>(() => access.MoveToTenantAsync(id, 100, "share", TestToken));
        Assert.NotNull(await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken));
        Assert.Null(await fixture.Sub.GetMetadataAsync("pg://share/100/blocked/a.pdf", TestToken));
        Assert.Equal(new StorageAccessUsage(0, 0, 1, null), access.Usage);
    }

    [Fact]
    public async Task ParallelFolderMoveHonorsSharedBudgetPerFile()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        await PutAsync("batch/a.pdf");
        await PutAsync("batch/b.pdf");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read | Delete | List).ForTenant(100, Write).WithLimits(3), TestToken);
        var source = access.ForTenant(42).GetBasket("share").Folder("batch");
        var target = access.ForTenant(100).GetBasket("share").Folder("batch");
        var result = await source.MoveToAsync(target, new TransferOptions
        {
            MaxDegreeOfParallelism = 2,
            RequireUnchangedSource = true
        }, TestToken);
        var moved = Assert.Single(result.Succeeded);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(result.Failed).Exception);
        Assert.Equal(3, access.Usage.BytesRead);
        Assert.Equal(3, access.Usage.BytesWritten);
        foreach (var name in new[] { "batch/a.pdf", "batch/b.pdf" })
        {
            bool success = moved.Id.FileName == name;
            Assert.Equal(success, await fixture.Sub.GetMetadataAsync($"pg://share/100/{name}", TestToken) != null);
            Assert.Equal(!success, await fixture.Sub.GetMetadataAsync($"pg://share/42/{name}", TestToken) != null);
        }
    }

    [Fact]
    public async Task PermissionsAndFolderLimitsStopMovesBeforeMutation()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var id = await PutAsync("limits/a.pdf");
        var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
        foreach (var request in new[]
        {
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Write),
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Read),
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Write, "share", "limits", [".txt"]),
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Write, "share", "other"),
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Write, "share", "limits", maxFileBytes: 2)
        })
        {
            await using var access = await factory.CreateAsync(request, TestToken);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.MoveToTenantAsync(id, 100, "share", TestToken));
            Assert.Equal(0, access.Usage.BytesWritten);
        }
        await using var limited = await factory.CreateAsync(new StorageAccessRequest()
            .ForTenant(42, Read | Delete, maxFileBytes: 2).ForTenant(100, Write), TestToken);
        await Assert.ThrowsAsync<FileNotFoundException>(() => limited.MoveToTenantAsync(id, 100, "share", TestToken));
        Assert.NotNull(await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken));
        Assert.Null(await fixture.Sub.GetMetadataAsync("pg://share/100/limits/a.pdf", TestToken));
    }

    [Fact]
    public async Task SeparateDatabaseIsRejectedWithoutCopyDeleteFallback()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = "postgres" };
        await using var other = IPgDataSource.Create(connectionString.ConnectionString);
        await using var root = Create(other);
        await using var scope = root.CreateAsyncScope();
        var id = await PutAsync("foreign/a.pdf");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read | Delete).ForTenant(100, Write).WithLimits(3), TestToken);
        await Assert.ThrowsAsync<NotSupportedException>(() => access.MoveToTenantAsync(id, 100, "archive", TestToken));
        Assert.NotNull(await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken));
        Assert.Equal(new StorageAccessUsage(0, 0, 1, null), access.Usage);
        var copy = await access.CopyToTenantAsync(id, 100, "archive", TestToken);
        Assert.Equal("pg://archive/100/foreign/a.pdf", copy.Id.ToString());
        Assert.Equal(new StorageAccessUsage(3, 3, 2, null), access.Usage);
        Assert.Contains(_policy.Events, e => e.Operation == "download");
        Assert.Single(_policy.Events, e => e is { Operation: "upload", Outcome: StorageAuditOutcome.Succeeded });
    }

    [Theory]
    [InlineData("revoke", true)]
    [InlineData("revoke", false)]
    [InlineData("change", true)]
    [InlineData("expire", true)]
    [InlineData("expire", false)]
    public async Task RejectsInvalidatedTransferWhileWaitingForRowLock(string reason, bool move)
    {
        var id = await PutAsync($"race/{reason}-{move}.pdf");
        await PutAsync("race/provision.pdf", 100);
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, move ? Read | Delete : Read).ForTenant(100, Write)
                .WithTtl(TimeSpan.FromMinutes(5)), TestToken);

        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var tx = await connection.BeginTransactionAsync(TestToken);
        await using var cmd = new NpgsqlCommand(
            move ? "UPDATE access_files SET version=gen_random_uuid() WHERE tenant_id=42 AND path=@path"
                : "UPDATE access_files SET path=@path WHERE tenant_id=100 AND path='race/provision.pdf'", connection, tx);
        cmd.Parameters.AddWithValue("path", id.FileName);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(TestToken));
        Task transfer = move ? access.MoveToTenantAsync(id, 100, "share", TestToken)
            : access.CopyToTenantAsync(id, 100, "share", TestToken);
        // Observe the actual blocked DELETE or INSERT, not just the preceding metadata lookup.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        wait.CancelAfter(TimeSpan.FromSeconds(15));
        cmd.Parameters.Clear();
        cmd.CommandText = """
            SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype='transactionid'
              AND transactionid = pg_current_xact_id()::xid AND NOT granted)
            """;
        while (await cmd.ExecuteScalarAsync(wait.Token) is not true)
        {
            if (transfer.IsCompleted) Assert.Fail("Transfer did not wait for the locked row.");
            await Task.Delay(10, wait.Token);
        }
        if (reason == "expire")
        {
            // The UPDATE rolls back. The SQL transfer can now succeed, but the pre-commit guard must veto it.
            _clock.AdvanceWithoutTimer();
            await tx.RollbackAsync(TestToken);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => transfer);
            Assert.Contains(_policy.Events, e => e.EndReason == AccessSessionEndReason.Expired);
        }
        else if (reason == "revoke")
        {
            await access.DisposeAsync();
            await tx.RollbackAsync(TestToken);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer);
        }
        else
        {
            await tx.CommitAsync(TestToken);
            await Assert.ThrowsAsync<IOException>(() => transfer);
        }
        Assert.NotNull(await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken));
        Assert.Null(await fixture.Sub.GetMetadataAsync($"pg://share/100/{id.FileName}", TestToken));
        Assert.Equal(0, access.Usage.BytesRead);
        Assert.Equal(0, access.Usage.BytesWritten);
        Assert.Equal(1, access.Usage.OperationCount);
    }

    [Fact]
    public async Task CopyByIdUsesInsertSelectWithReadAndCreateOnly()
    {
        var id = await PutAsync("native/a.pdf");
        await using var connection = await fixture.DataSource.OpenDbConnectionAsync(TestToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE FUNCTION check_copy() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF current_query() NOT ILIKE '%SELECT%FROM%access_files%INSERT INTO%SELECT%' THEN
                    RAISE EXCEPTION 'Expected server-side copy';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER check_copy BEFORE INSERT ON access_files
            FOR EACH ROW WHEN (NEW.tenant_id=100 AND NEW.path LIKE 'native/%') EXECUTE FUNCTION check_copy()
            """;
        await command.ExecuteNonQueryAsync(TestToken);
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest()
                .ForTenant(42, Read, "share", "native", [".pdf"], 3)
                .ForTenant(100, CreateOnly, "share", "native", [".pdf"], 3)
                .WithLimits(9, 3), TestToken);
        var source = await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken);
        var copy = await access.CopyToTenantAsync(id, 100, "share", TestToken);
        Assert.Equal("pg://share/100/native/a.pdf", copy.Id.ToString());
        var metadata = await fixture.Sub.GetMetadataAsync(copy.Id.ToString(), TestToken);
        Assert.Equal("{}", metadata?.MetadataJson);
        Assert.Equal(TestValue.Required(source).ETag, (await fixture.Sub.GetMetadataAsync(id.ToString(), TestToken))?.ETag);
        Assert.Equal(new StorageAccessUsage(3, 3, 1, null), access.Usage);
        Assert.Contains(_policy.Events, e => e is { Operation: "copy", TenantId: 42, Outcome: StorageAuditOutcome.Succeeded });
        Assert.Contains(_policy.Events, e => e is { Operation: "upload", TenantId: 100, Outcome: StorageAuditOutcome.Succeeded });
        Assert.DoesNotContain(_policy.Events, e => e.Operation is "download" or "delete");
        await Assert.ThrowsAsync<IOException>(() => access.CopyToTenantAsync(id, 100, "share", TestToken));
        Assert.Equal(TestValue.Required(metadata).ETag, (await fixture.Sub.GetMetadataAsync(copy.Id.ToString(), TestToken))?.ETag);
        var file = access.ForTenant(42).GetBasket("share").File(id.FileName);
        var target = access.ForTenant(100).GetBasket("share").File("native/b.pdf");
        await file.CopyToAsync(target, TestToken);
        Assert.Equal(new StorageAccessUsage(6, 6, 3, null), access.Usage);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.CopyToTenantAsync(id, 100, "share", TestToken));
    }

    [Fact]
    public async Task ParallelCopyAcrossPoolsSharesBudgetAndPreservesBothSources()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        await PutAsync("copies/a.pdf");
        await PutAsync("copies/b.pdf");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, ReadOnly, "share").ForTenant(100, Write, "archive").WithLimits(3), TestToken);
        var source = access.ForTenant(42).GetBasket("share").Folder("copies");
        var target = access.ForTenant(100).GetBasket("archive").Folder("copies");
        var result = await source.CopyToAsync(target, new TransferOptions { MaxDegreeOfParallelism = 2 }, TestToken);
        var copy = Assert.Single(result.Succeeded);
        Assert.Equal("archive", copy.Id.Basket);
        Assert.Equal(100, copy.Id.TenantId);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(result.Failed).Exception);
        Assert.Equal(3, access.Usage.BytesRead);
        Assert.Equal(3, access.Usage.BytesWritten);
        Assert.DoesNotContain(_policy.Events, e => e.Operation is "download" or "delete");
        foreach (var name in new[] { "copies/a.pdf", "copies/b.pdf" })
            Assert.NotNull(await fixture.Sub.GetMetadataAsync($"pg://share/42/{name}", TestToken));
    }

    [Fact]
    public async Task CopyRejectsMissingGrantsAndOversizedFiles()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var id = await PutAsync("restricted/a.pdf");
        var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
        foreach (var request in new[]
        {
            new StorageAccessRequest().ForTenant(42, List).ForTenant(100, Write),
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Read),
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Write, "share", "restricted", [".txt"]),
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Write, "share", "other"),
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Write, maxFileBytes: 2),
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Write).WithLimits(2)
        })
        {
            await using var access = await factory.CreateAsync(request, TestToken);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.CopyToTenantAsync(id, 100, "share", TestToken));
            Assert.Equal(0, access.Usage.BytesWritten);
        }
        await using var limited = await factory.CreateAsync(new StorageAccessRequest()
            .ForTenant(42, Read, maxFileBytes: 2).ForTenant(100, Write), TestToken);
        await Assert.ThrowsAsync<FileNotFoundException>(() => limited.CopyToTenantAsync(id, 100, "share", TestToken));
        Assert.Null(await fixture.Sub.GetMetadataAsync("pg://share/100/restricted/a.pdf", TestToken));
    }
}
