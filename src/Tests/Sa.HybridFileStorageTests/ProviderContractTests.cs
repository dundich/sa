using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Providers;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sa.HybridFileStorageTests;

public sealed class ProviderContractTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly FileId Source = FileId.Parse("probe://docs/42/file.pdf");

    [Fact]
    public void Hybrid_DoesNotGrantProviderAssembliesInternalAccess()
    {
        var friends = typeof(IFileStorage).Assembly.GetCustomAttributes<InternalsVisibleToAttribute>()
            .Select(a => new AssemblyName(a.AssemblyName).Name);
        Assert.DoesNotContain("Sa.HybridFileStorage.FileSystem", friends);
        Assert.DoesNotContain("Sa.HybridFileStorage.S3", friends);
        Assert.DoesNotContain("Sa.HybridFileStorage.Postgres", friends);
    }

    [Theory]
    [InlineData("file.pdf", null, "application/pdf")]
    [InlineData("file.pdf", "text/plain", "text/plain")]
    [InlineData("file", null, "application/octet-stream")]
    public void Upload_ResolvesContentType(string name, string? contentType, string expected)
    {
        var input = new UploadFileInput { FileName = name, ContentType = contentType };
        Assert.Equal(expected, input.ResolveContentType());
    }

    [Fact]
    public async Task ProviderStreams_BoundReadsAndRetainSourceOwnership()
    {
        string path;
        await using (var file = ProviderStreams.OpenTemporary())
        {
            path = file.Name;
            await file.WriteAsync(new byte[] { 1, 2, 3, 4 }, TestToken);
            file.Position = 1;
            using (var slice = ProviderStreams.LimitRead(file, 2, TestToken))
            {
                Assert.Equal(2, slice.ReadByte());
                var buffer = new byte[4];
                Assert.Equal(1, await slice.ReadAsync(buffer, TestToken));
                Assert.Equal(3, buffer[0]);
                Assert.Equal(-1, slice.ReadByte());
            }
            Assert.Equal(4, file.ReadByte());
            Assert.Throws<ArgumentOutOfRangeException>(() => ProviderStreams.LimitRead(file, -1, TestToken));
        }
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReadWindow_ObservesLifetimeCancellation()
    {
        using var stop = new CancellationTokenSource();
        using var slice = ProviderStreams.LimitRead(Stream.Null, 1, stop.Token);
        stop.Cancel();
        var error = Assert.ThrowsAny<OperationCanceledException>(() => slice.ReadByte());
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [Fact]
    public void DefaultGuard_CannotAuthorizeCommit()
        => Assert.Throws<InvalidOperationException>(() => default(TransferGuard).Check());

    [Fact]
    public async Task ExternalProvider_DispatchesRangeAndDistinguishesConflictsFromOtherFailures()
    {
        var probe = new ExternalProvider();
        using var root = new ServiceCollection()
            .AddSaHybridFileStorage(h => h.AddStorage(_ => probe)
                .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "archive" }))
            .BuildServiceProvider();
        var storage = root.GetRequiredService<IHybridFileStorage>();
        using var buffer = new MemoryStream();
        await storage.DownloadRangeAsync(Source, 1, 2, buffer, TestToken);
        Assert.Equal(new byte[] { 2, 3 }, buffer.ToArray());

        var options = new TransferOptions { ConflictPolicy = ConflictPolicy.Skip };
        var skipped = await storage.CopyAsync(Source, "archive", options, TestToken);
        Assert.True(skipped.Skipped);
        probe.Error = new IOException("The file already exists.");
        var error = await Assert.ThrowsAsync<IOException>(() => storage.CopyAsync(Source, "archive", options, TestToken));
        Assert.Same(probe.Error, error);
    }

    private sealed class ExternalProvider : IFileStorage, IRangeSource, INativeTransfer
    {
        public string Basket => Source.Basket;
        public string StorageType => Source.StorageType;
        public bool IsReadOnly => true;
        public StorageCapabilities Capabilities => StorageCapabilities.Read | StorageCapabilities.Metadata
            | StorageCapabilities.NativeCopy | StorageCapabilities.RangeRead;
        public IOException Error { get; set; } = StorageConflict.AlreadyExists();
        public bool CanProcess(string fileId) => fileId == Source.ToString();

        public async Task ReadRangeAsync(FileId id, long offset, long length,
            Func<Stream, long?, CancellationToken, Task> consume, CancellationToken ct)
        {
            using var file = new MemoryStream([1, 2, 3, 4]) { Position = offset };
            using var slice = ProviderStreams.LimitRead(file, length, ct);
            await consume(slice, file.Length, ct);
        }

        public Task<StorageResult?> TryTransferAsync(FileId source, IFileStorage destination, UploadFileInput input,
            FileMetadata metadata, bool move, CancellationToken ct) => throw Error;

        public Task<FileMetadata?> GetMetadataAsync(string fileId, CancellationToken cancellationToken = default)
            => Task.FromResult<FileMetadata?>(new FileMetadata
            {
                Basket = Basket,
                StorageType = StorageType,
                FileName = Source.FileName,
                TenantId = Source.TenantId,
                Length = 4
            });

        public Task<StorageResult> UploadAsync(UploadFileInput metadata, Stream fileStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DownloadAsync(string fileId, Func<Stream, CancellationToken, Task> loadStream, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(string fileId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
