using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;

namespace Sa.Data.TempFolderTests;

public sealed class PublicContractTests : IDisposable
{
    private readonly string _root = TestTemp.NewRoot();
    private readonly ServiceProvider _provider;
    private readonly ITempFolderTransfers _folder;
    private readonly ITempFolderTransfers _target;
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public PublicContractTests()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("files", b => b.Defaults(o => o.RootPath = Path.Combine(_root, "files")));
        services.AddSaTempFolder("target", b => b.Defaults(o =>
        {
            o.RootPath = Path.Combine(_root, "target");
            o.OverwriteFiles = false;
        }));
        _provider = services.BuildServiceProvider();
        _folder = Assert.IsAssignableFrom<ITempFolderTransfers>(_provider.GetRequiredKeyedService<ITempFolder>("files"));
        _target = Assert.IsAssignableFrom<ITempFolderTransfers>(_provider.GetRequiredKeyedService<ITempFolder>("target"));
    }

    public void Dispose()
    {
        _provider.Dispose();
        TestTemp.TryDelete(_root);
    }

    [Theory]
    [InlineData(FileTransferMode.Move)]
    [InlineData(FileTransferMode.Copy)]
    public async Task Transfer_RejectsVetoCancellationAndConflictWithoutLosingSource(FileTransferMode mode)
    {
        using var stream = new MemoryStream([42]);
        var file = await _folder.CreateNewAsync(stream, "source", TestToken);
        Assert.True(stream.CanRead);
        var options = new FileTransferOptions
        {
            ExpectedSource = new FileStamp(1, File.GetLastWriteTimeUtc(file.AbsolutePath)),
            Mode = mode,
            WriteMode = FileTransferWriteMode.CreateNew,
            CheckAccess = static () => throw new InvalidOperationException("veto")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _folder.TransferAsync("source", _folder, "target", options, TestToken).AsTask());
        Assert.False(File.Exists(Path.Combine(_folder.RootPath, "target")));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _folder.TransferAsync("source", _folder, "target", options with { CheckAccess = cancel.Cancel }, cancel.Token).AsTask());
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.False(File.Exists(Path.Combine(_folder.RootPath, "target")));
        var target = await _folder.CreateNewAsync(Stream.Null, "target", TestToken);
        options = options with { CheckAccess = null };
        var conflict = await Assert.ThrowsAsync<DestinationExistsException>(() =>
            _folder.TransferAsync("source", _folder, "target", options, TestToken).AsTask());
        Assert.Equal(target.AbsolutePath, conflict.DestinationPath);
        Assert.Equal(0, new FileInfo(target.AbsolutePath).Length);
        Assert.True(_folder.CanTransferTo(_target));
        var result = await _folder.TransferAsync("source", _target, "published", options, TestToken);
        Assert.Equal(mode == FileTransferMode.Copy, File.Exists(file.AbsolutePath));
        Assert.Equal("published", result.RelativePath);
        Assert.Equal(Path.Combine(_target.RootPath, "published"), result.AbsolutePath);
        Assert.Equal(1, new FileInfo(result.AbsolutePath).Length);
        Assert.Empty(Directory.GetFiles(_folder.RootPath, "*.tmp"));
    }

    [Theory]
    [InlineData(FileTransferMode.Move)]
    [InlineData(FileTransferMode.Copy)]
    public async Task Transfer_RechecksStampAfterFinalCallback(FileTransferMode mode)
    {
        var file = await _folder.CreateNewAsync(Stream.Null, "source", TestToken);
        int checks = 0;
        var options = new FileTransferOptions
        {
            Mode = mode,
            ExpectedSource = new FileStamp(0, File.GetLastWriteTimeUtc(file.AbsolutePath)),
            CheckAccess = () =>
            {
                if (++checks == (mode == FileTransferMode.Copy ? 2 : 1))
                    File.AppendAllText(file.AbsolutePath, "changed");
            }
        };
        await Assert.ThrowsAsync<IOException>(() =>
            _folder.TransferAsync("source", _target, "other", options, TestToken).AsTask());
        Assert.True(File.Exists(file.AbsolutePath));
        Assert.Empty(Directory.GetFiles(_target.RootPath));
    }

    [Fact]
    public async Task Transfer_CallbackDoesNotBlockIndependentPublication()
    {
        await _folder.CreateNewAsync(Stream.Null, "source", TestToken);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new FileTransferOptions
        {
            Mode = FileTransferMode.Move,
            CheckAccess = () =>
            {
                entered.SetResult();
                release.Wait(TestToken);
            }
        };
        var move = Task.Run(async () => await _folder.TransferAsync("source", _folder, "moved", options, TestToken), TestToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        var write = Task.Run(async () => await _target.CreateNewAsync(Stream.Null, "other", TestToken), TestToken);
        try
        {
            await write.WaitAsync(TimeSpan.FromSeconds(10), TestToken);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(move, write);
        }
    }

    [Theory]
    [InlineData(FileTransferMode.Copy)]
    [InlineData(FileTransferMode.Move)]
    public async Task Transfer_UsesPlatformCaseRule(FileTransferMode mode)
    {
        await _folder.CreateNewAsync(Stream.Null, "sample", TestToken);
        var options = new FileTransferOptions { Mode = mode };
        if (File.Exists(Path.Combine(_folder.RootPath, "Sample")))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _folder.TransferAsync("sample", _folder, "Sample", options, TestToken).AsTask());
            return;
        }
        var result = await _folder.TransferAsync("sample", _folder, "Sample", options, TestToken);
        Assert.True(File.Exists(result.AbsolutePath));
        Assert.Equal(mode == FileTransferMode.Copy, File.Exists(Path.Combine(_folder.RootPath, "sample")));
    }

    [Fact]
    public async Task Transfer_DefaultHonoursTargetPolicy()
    {
        await _folder.CreateNewAsync(Stream.Null, "source", TestToken);
        var existing = await _target.CreateNewAsync(Stream.Null, "target", TestToken);
        var error = await Assert.ThrowsAsync<DestinationExistsException>(() =>
            _folder.TransferAsync("source", _target, "target", new(), TestToken).AsTask());
        Assert.Equal(existing.AbsolutePath, error.DestinationPath);
        await _target.TransferAsync("target", _folder, "source", new(), TestToken);
        Assert.True(File.Exists(existing.AbsolutePath));
    }
}
