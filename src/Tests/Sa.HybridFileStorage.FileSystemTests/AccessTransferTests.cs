using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sa.HybridFileStorage.Domain;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorage.FileSystemTests;

public sealed class AccessTransferTests : IDisposable
{
    private sealed class Policy : IStorageAuthorization, IStorageAudit, ITenantContext
    {
        public int TenantId => 42;
        public List<StorageAuditEvent> Events { get; } = [];
        public void Record(StorageAuditEvent entry) { lock (Events) Events.Add(entry); }
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(true);
    }

    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly Policy _policy = new();
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private ServiceProvider Create() => new ServiceCollection()
        .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
        .AddSingleton<ILoggerFactory, NullLoggerFactory>()
        .AddSingleton<ITenantContext>(_policy)
        .AddSingleton<IStorageAuthorization>(_policy).AddSingleton<IStorageAudit>(_policy)
        .AddFsStorage(_root)
        .AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant).EnableAccess())
        .BuildServiceProvider(validateScopes: true);

    public void Dispose() => Directory.Delete(_root, true);

    private FileId Seed(string file)
    {
        string path = Path.Combine(_root, "share", "42", "reports");
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, file), [1, 2, 3]);
        return FileId.Parse($"fs://share/42/reports/{file}");
    }

    [Fact]
    public async Task NativeCopyAndMoveCheckBothSidesAndDoNotDownload()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>();
        var id = Seed("отчёт.txt");
        await using var access = await factory.CreateAsync(new StorageAccessRequest()
            .ForTenant(42, Read | Delete, "share", "reports", [".txt"], 3)
            .ForTenant(100, CreateOnly, "share", "reports", [".txt"], 3).WithLimits(6), TestToken);
        var copy = await access.CopyToTenantAsync(id, 100, "share", TestToken);
        Assert.Null(copy.LocalPath);
        Assert.Equal("fs://share/100/reports/отчёт.txt", copy.Id.ToString());
        string original = Path.Combine(_root, "share", "42", "reports", "отчёт.txt");
        string target = Path.Combine(_root, "share", "100", "reports", "отчёт.txt");
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(target));
        File.WriteAllBytes(target, [4]);
        await Assert.ThrowsAsync<IOException>(() => access.MoveToTenantAsync(id, 100, "share", TestToken));
        Assert.True(File.Exists(original));
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(target));
        File.Delete(target);
        var move = await access.MoveToTenantAsync(id, 100, "share", TestToken);
        Assert.True(move.SourceDeleted);
        Assert.False(File.Exists(original));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(target));
        Assert.Equal(new StorageAccessUsage(6, 6, 3, null), access.Usage);
        Assert.DoesNotContain(_policy.Events, e => e.Operation == "download");
        Assert.Contains(_policy.Events, e => e.Operation == "delete" && e.TenantId == 42);
    }

    [Fact]
    public async Task FolderMoveRequiresAtomicRenameAndHonorsByteLimit()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        Seed("a.txt");
        Seed("b.txt");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, ReadOnly | Delete).ForTenant(100, Write).WithLimits(3), TestToken);
        var from = access.ForTenant(42).GetBasket("share").Folder("reports");
        var to = access.ForTenant(100).GetBasket("share").Folder("reports");
        var result = await from.MoveToAsync(to, new TransferOptions { RequireUnchangedSource = true }, TestToken);
        Assert.Single(result.Succeeded);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(result.Failed).Exception);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "share", "42", "reports")));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "share", "100", "reports")));
        Assert.Equal(3, access.Usage.BytesWritten);
        Assert.DoesNotContain(_policy.Events, e => e.Operation == "download");
    }

    [Fact]
    public async Task DeniedTransfersLeaveSourceUntouched()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var id = Seed("a.txt");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, Read).ForTenant(100, Write, maxFileBytes: 2), TestToken);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.MoveToTenantAsync(id, 100, "share", TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.CopyToTenantAsync(id, 100, "share", TestToken));
        Assert.False(Directory.Exists(Path.Combine(_root, "share", "100")));
        Assert.Equal(0, access.Usage.BytesWritten);
    }

    [Fact]
    public async Task StagingFilesAreInvisibleToAccess()
    {
        await using var root = Create();
        await using var scope = root.CreateAsyncScope();
        var id = Seed($".sa-{Guid.CreateVersion7():N}.tmp");
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(
            new StorageAccessRequest().ForTenant(42, ReadOnly).ForTenant(100, Write), TestToken);
        var folder = access.ForTenant(42).GetBasket("share").Folder("reports");
        Assert.Empty(await folder.ListAsync(TestToken).ToListAsync(TestToken));
        Assert.False(await access.ExistsAsync(id, TestToken));
    }
}
