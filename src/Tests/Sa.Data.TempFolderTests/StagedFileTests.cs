using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;
using Folder = Sa.Data.TempFolder.TempFolder;

namespace Sa.Data.TempFolderTests;

public sealed class StagedFileTests : IDisposable
{
    private readonly string _root = TestTemp.NewRoot();
    private readonly ServiceProvider _provider;
    private readonly Folder _folder;
    private readonly List<bool> _events = [];
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public StagedFileTests()
    {
        _provider = new ServiceCollection().AddSaTempFolder("files", b => b.Defaults(o =>
        {
            o.RootPath = _root;
            o.TrackVolume = true;
            o.MaxTotalSize = 5;
            o.OnVolumeExceeded = e => _events.Add(e.Exceeded);
        })).BuildServiceProvider();
        _folder = Assert.IsType<Folder>(_provider.GetRequiredKeyedService<ITempFolder>("files"));
    }

    public void Dispose()
    {
        _provider.Dispose();
        TestTemp.TryDelete(_root);
    }

    [Theory]
    [InlineData("top/inner/final", true)]
    [InlineData("top/inner/final", false)]
    [InlineData("final", true)]
    [InlineData("final", false)]
    public async Task Transfer_UnpublishedCopyIsInvisibleToListingAndVolume(string destination, bool veto)
    {
        await File.WriteAllBytesAsync(Path.Combine(_root, "input"), [1, 2, 3, 4], TestToken);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        var options = new FileTransferOptions
        {
            CheckAccess = () =>
            {
                if (++calls != 2) return;
                ready.SetResult();
                release.Wait(TestToken);
                if (veto) throw new InvalidOperationException("Veto");
            }
        };
        var transfer = Task.Run(async () => await _folder.TransferAsync("input", _folder, destination, options, TestToken), TestToken);
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
            Assert.Single(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
            Assert.Empty(await ListedTemporaryFilesAsync());
            Assert.Equal(4, await _folder.ScanVolumeAsync(TestToken));
            Assert.Empty(_events);
        }
        finally
        {
            release.Set();
            if (veto) await Assert.ThrowsAsync<InvalidOperationException>(() => transfer);
            else await transfer;
        }
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
        Assert.Equal(veto ? 4 : 8, await _folder.ScanVolumeAsync(TestToken));
        if (veto) Assert.Empty(_events);
        else Assert.True(Assert.Single(_events));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_HidesOnlyTheOwnedFileAndPreservesUserTemporaryFiles(bool createOnly)
    {
        var userName = $".sa-{Guid.CreateVersion7():N}.tmp";
        await File.WriteAllBytesAsync(Path.Combine(_root, userName), [1, 2], TestToken);
        await File.WriteAllBytesAsync(Path.Combine(_root, "ordinary.tmp"), [3], TestToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new GatedStream([1, 2, 3, 4], entered, release.Task);
        var write = createOnly ? _folder.CreateNewAsync(source, "result.tmp", TestToken) :
            _folder.WriteAsync(source, "result.tmp", TestToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
            Assert.Equal(3, Directory.GetFiles(_root, "*.tmp").Length);
            var names = await ListedTemporaryFilesAsync();
            Assert.Equal(2, names.Count);
            Assert.Contains(userName, names);
            Assert.Contains("ordinary.tmp", names);
            Assert.Equal(3, await _folder.ScanVolumeAsync(TestToken));
        }
        finally
        {
            release.SetResult();
            await write;
        }
        Assert.Contains("result.tmp", await ListedTemporaryFilesAsync());
        Assert.Equal(7, await _folder.ScanVolumeAsync(TestToken));
    }

    private async Task<List<string>> ListedTemporaryFilesAsync()
    {
        var names = new List<string>();
        await foreach (var path in _folder.EnumerateFilesAsync("*.tmp", recursive: true, cancellationToken: TestToken))
            names.Add(Path.GetFileName(path));
        return names;
    }

    [Fact]
    public async Task FailedCreation_NeverDeletesAnUnownedFile()
    {
        var staging = new Folder.StagedFile(_folder, _root);
        await File.WriteAllTextAsync(staging.FilePath, "owned by user", TestToken);
        using (staging)
        {
            await Assert.ThrowsAsync<IOException>(() => staging.WriteAsync(Stream.Null, TestToken));
        }
        Assert.Equal("owned by user", await File.ReadAllTextAsync(staging.FilePath, TestToken));
        Assert.Single(await ListedTemporaryFilesAsync());
    }

    [Theory]
    [InlineData(VolumeCache.RootFiles)]
    [InlineData("top")]
    public void InvalidationDuringScan_RejectsLateCacheWrite(string key)
    {
        var cache = new VolumeCache();
        var stamp = DateTime.UnixEpoch;
        Assert.False(cache.TryGet(key, stamp, out _, out var before));
        cache.Invalidate(key);
        cache.Store(key, stamp, 8, before);
        Assert.False(cache.TryGet(key, stamp, out _, out var after));
        cache.Store(key, stamp, 4, after);
        Assert.True(cache.TryGet(key, stamp, out var size, out _));
        Assert.Equal(4, size);
    }
}
