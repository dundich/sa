using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;
using System.Runtime.InteropServices;

namespace Sa.Data.TempFolderTests;

public sealed class HardLinkTests
{
    [Theory]
    [InlineData(FileTransferWriteMode.Default)]
    [InlineData(FileTransferWriteMode.CreateNew)]
    public async Task Move_ExistingHardLink_NeverReportsSuccessOrUnlinksEitherName(FileTransferWriteMode mode)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            Assert.Skip("This test exercises POSIX rename semantics.");

        var root = TestTemp.NewRoot();
        try
        {
            using var provider = new ServiceCollection()
                .AddSaTempFolder("files", b => b.Defaults(o => o.RootPath = root))
                .BuildServiceProvider();
            var folder = Assert.IsAssignableFrom<ITempFolderTransfers>(provider.GetRequiredKeyedService<ITempFolder>("files"));
            var source = Path.Combine(root, "original");
            var alias = Path.Combine(root, "alias");
            await File.WriteAllTextAsync(source, "payload", TestTemp.Token);
            if (Link(source, alias) != 0)
                Assert.Skip($"Cannot create a hard link on this volume (errno {Marshal.GetLastPInvokeError()}).");

            var options = new FileTransferOptions { Mode = FileTransferMode.Move, WriteMode = mode };
            var error = await Assert.ThrowsAnyAsync<IOException>(() =>
                folder.TransferAsync(source, folder, alias, options, TestTemp.Token).AsTask());
            if (mode == FileTransferWriteMode.CreateNew) Assert.IsType<DestinationExistsException>(error);
            Assert.Equal("payload", await File.ReadAllTextAsync(source, TestTemp.Token));
            Assert.Equal("payload", await File.ReadAllTextAsync(alias, TestTemp.Token));
        }
        finally
        {
            TestTemp.TryDelete(root);
        }
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Link(string source, string destination);
}
