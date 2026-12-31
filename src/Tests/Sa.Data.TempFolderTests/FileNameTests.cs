using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;
using System.Security;

namespace Sa.Data.TempFolderTests;

public sealed class FileNameTests : IDisposable
{
    private readonly string _root = TestTemp.NewRoot();
    private readonly ServiceProvider _provider;
    private readonly ITempFolderTransfers _folder;

    public FileNameTests()
    {
        _provider = new ServiceCollection()
            .AddSaTempFolder("files", b => b.Defaults(o => o.RootPath = Path.Combine(_root, "files")))
            .BuildServiceProvider();
        _folder = Assert.IsAssignableFrom<ITempFolderTransfers>(_provider.GetRequiredKeyedService<ITempFolder>("files"));
    }

    public void Dispose()
    {
        _provider.Dispose();
        TestTemp.TryDelete(_root);
    }

    [Theory]
    [InlineData(" x")]
    [InlineData("x ")]
    public async Task ImportAndMove_KeepDistinctNames(string name)
    {
        var original = await _folder.WriteAsync(Stream.Null, "x", TestTemp.Token);
        if (OperatingSystem.IsWindows() && name.EndsWith(' '))
        {
            await Assert.ThrowsAsync<SecurityException>(() => _folder.TransferAsync(name, _folder, "other",
                new() { Mode = FileTransferMode.Move }, TestTemp.Token).AsTask());
            Assert.True(File.Exists(original.AbsolutePath));
            return;
        }

        string external = Path.Combine(_root, name);
        await File.WriteAllTextAsync(external, "new", TestTemp.Token);
        var imported = await _folder.CopyFileAsync(external, ".", TestTemp.Token);
        Assert.Equal(name, imported.RelativePath);
        Assert.Equal(0, new FileInfo(original.AbsolutePath).Length);

        var moved = await _folder.TransferAsync(name, _folder, "other", new() { Mode = FileTransferMode.Move }, TestTemp.Token);
        Assert.Equal("new", await File.ReadAllTextAsync(moved.AbsolutePath, TestTemp.Token));
        Assert.False(File.Exists(imported.AbsolutePath));
        Assert.True(File.Exists(original.AbsolutePath));
        Assert.False(await _folder.DeleteFileAsync(name, TestTemp.Token));
        Assert.True(File.Exists(original.AbsolutePath));
    }

    [Theory]
    [InlineData("x\t")]
    [InlineData("\nx")]
    public void Resolve_RejectsControlCharactersAtEdges(string name)
    {
        Assert.Throws<SecurityException>(() => PathGuard.Resolve(_root, name));
    }

    [Fact]
    public void Resolve_WindowsSuffixRulesOnlyApplyToCompletedNames()
    {
        new TempFolderOptions { RootPath = _root, FolderPrefix = "job." }.Validate();
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<SecurityException>(() => PathGuard.Resolve(_root, "dir./file"));
            Assert.Throws<SecurityException>(() => PathGuard.Resolve(_root, "dir /file"));
        }
        else
        {
            Assert.Equal(Path.Combine(_root, "dir.", "file"), PathGuard.Resolve(_root, "dir./file"));
            Assert.Equal(Path.Combine(_root, "dir ", "file"), PathGuard.Resolve(_root, "dir /file"));
        }
    }
}
