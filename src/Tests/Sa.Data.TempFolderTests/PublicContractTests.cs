using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;

namespace Sa.Data.TempFolderTests;

public sealed class PublicContractTests
{
    [Fact]
    public async Task GuardedMove_RejectsVetoAndExistingDestinationWithoutLosingSource()
    {
        string root = TestTemp.NewRoot();
        try
        {
            var services = new ServiceCollection();
            services.AddSaTempFolder("files", b => b.Options(o => o.Configure(x => x.RootPath = root)));
            await using var provider = services.BuildServiceProvider();
            var folder = Assert.IsAssignableFrom<ITempFolderTransfers>(provider.GetRequiredKeyedService<ITempFolder>("files"));
            var ct = TestContext.Current.CancellationToken;
            using var stream = new MemoryStream([42]);
            var file = await folder.CreateNewAsync(stream, "source", ct);
            Assert.True(stream.CanRead);
            var guard = new FileTransferGuard(1, File.GetLastWriteTimeUtc(file.AbsolutePath), true, true,
                static () => throw new InvalidOperationException("veto"));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                folder.TransferGuardedAsync("source", folder, "target", guard, ct));
            Assert.False(File.Exists(Path.Combine(root, "target")));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                folder.TransferGuardedAsync("source", folder, "target", guard with { Check = cancel.Cancel }, cancel.Token));
            Assert.False(File.Exists(Path.Combine(root, "target")));
            var target = await folder.CreateNewAsync(Stream.Null, "target", ct);
            guard = guard with { Check = static () => { } };
            await Assert.ThrowsAsync<DestinationExistsException>(() =>
                folder.TransferGuardedAsync("source", folder, "target", guard, ct));
            Assert.Equal(0, new FileInfo(target.AbsolutePath).Length);
            await folder.TransferGuardedAsync("source", folder, "moved", guard, ct);
            Assert.False(File.Exists(file.AbsolutePath));
            Assert.Equal(1, new FileInfo(Path.Combine(root, "moved")).Length);
        }
        finally
        {
            TestTemp.TryDelete(root);
        }
    }
}
