using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorageTests;

public sealed partial class AccessTests
{
    [Fact]
    public async Task LocatorCannotBypassAccessScopeOrByteAccounting()
    {
        using var root = Create(new Policy());
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        using var source = new MemoryStream([1, 2]);
        var file = await sp.GetRequiredService<IHybridFileStorage>().GetBasket("docs").UploadAsync("x", source, TestToken);
        await using var access = await sp.GetRequiredService<IStorageAccessFactory>()
            .CreateAsync(new StorageAccessRequest().ForTenant(42, Read), TestToken);
        var options = new DownloadOptions { Locator = new() { Key = "untrusted", DataPartition = "x" } };
        await access.DownloadToAsync(file.Id, options, Stream.Null, TestToken);
        Assert.Equal(new StorageAccessUsage(2, 0, 1, null), access.Usage);
        var foreign = FileId.Parse("mem://docs/100/x");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.DownloadToAsync(foreign, options, Stream.Null, TestToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.GetInfoAsync(foreign, options, TestToken));
    }
}
