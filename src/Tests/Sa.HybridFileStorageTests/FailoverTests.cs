using Microsoft.Extensions.DependencyInjection;
using Sa.Fixture;
using Sa.HybridFileStorage;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.FileSystem;
using Sa.HybridFileStorage.Interceptors;

namespace Sa.HybridFileStorageTests;

public sealed class FailoverTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _cts = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _cts.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task ConsumerFailure_DoesNotReplayDownload()
    {
        var first = new FakeFileStorage("docs", "mem", hasFileOnDownload: true);
        var second = new FakeFileStorage("docs", "mem", hasFileOnDownload: true);
        using var provider = new ServiceCollection()
            .AddSingleton<IFileStorage>(first)
            .AddSingleton<IFileStorage>(second)
            .AddSaHybridFileStorage()
            .BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var failure = new IOException("Destination closed");

        var error = await Assert.ThrowsAsync<IOException>(() =>
            storage.DownloadAsync("mem://docs/1/x", (_, _) => Task.FromException(failure), _cts.Token));

        Assert.Same(failure, error);
        Assert.Equal(1, first.DownloadCount);
        Assert.Equal(0, second.DownloadCount);
    }

    [Fact]
    public async Task HybridFileStorage_AllStoragesFail_ThrowsWritableException()
    {
        // Arrange — two read-only storages, all operations should fail
        var services = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = string.Empty, IsReadOnly = true })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = string.Empty, IsReadOnly = true })
            .AddSaHybridFileStorage();

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act & Assert — upload should fail with writable exception (no writable storage)
        await Assert.ThrowsAsync<HybridFileStorageWritableException>(() =>
            storage.UploadAsync(string.Empty, new UploadFileInput { FileName = "fail.bin", TenantId = 1 }, FixtureHelper.GetByteStream(), _cts.Token));
    }

    [Fact]
    public async Task HybridFileStorage_FailoverToSecondStorage_Succeeds()
    {
        // Arrange — first storage blocks upload via interceptor, second accepts
        var blockedCount = 0;
        var interceptor = new CountingBlockInterceptor(() => { blockedCount++; });

        var services = new ServiceCollection()
            .AddSaFileSystemFileStorage("fs-failover", b => b
                .Options(ob => ob.Configure(x => x.Basket = "shared"))
                .TempFolder(tb => tb.Options(ob => ob.Configure(x =>
                    x.RootPath = $"failover_{Path.GetRandomFileName()}"))))
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" })
            .AddSaHybridFileStorage(b => b.ConfigureInterceptors((sp, c) => c.AddUploadInterceptor(interceptor)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act — upload blocked on filesystem by interceptor, should succeed on InMemory
        var input = new UploadFileInput { FileName = "failover.txt", TenantId = 1 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("shared", input, stream, _cts.Token);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(InMemoryFileStorage.DefaultStorageType, result.StorageType);
        Assert.Equal(1, blockedCount);
    }

    [Fact]
    public async Task HybridFileStorage_WritableException_WhenAllReadOnly()
    {
        // Arrange
        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b.ConfigureStorage((_, c) =>
                c.AddStorage(new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = string.Empty, IsReadOnly = true }))));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<HybridFileStorageWritableException>(() =>
            storage.UploadAsync(string.Empty, new UploadFileInput { FileName = "ro.bin", TenantId = 1 }, FixtureHelper.GetByteStream(), _cts.Token));

        Assert.Contains("read-only", ex.Message);
    }

    [Fact]
    public void HybridFileStorage_NoAvailableStorage_ThrowsOnResolve()
    {
        // Resolving used to succeed with an empty container, and the first upload then failed with
        // HybridFileStorageNoAvailableException — a message pointing at the call site rather than
        // at the missing registration. A missing provider is a startup mistake, so it now fails
        // where the mistake is.
        var services = new ServiceCollection()
            .AddSaHybridFileStorage();

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(
            () => provider.GetRequiredService<IHybridFileStorage>());

        Assert.Contains("No IFileStorage provider", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HybridFileStorage_GetMetadataAsync_MultipleProviders_ReturnsFirstMatch()
    {
        // Arrange — register two InMemory storages with different baskets
        var services = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "basket-a" })
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "basket-b" })
            .AddSaHybridFileStorage();

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Upload to first available storage
        var input = new UploadFileInput { FileName = "meta.txt", TenantId = 42 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("basket-a", input, stream, _cts.Token);

        // Act — GetMetadata should parse correctly regardless of which storage handled it
        var metadata = await storage.GetMetadataAsync(result.FileId, _cts.Token);

        // Assert
        Assert.NotNull(metadata);
        Assert.Equal(42, metadata.TenantId);
        Assert.Equal("meta.txt", metadata.FileName);
        Assert.Equal(InMemoryFileStorage.DefaultStorageType, metadata.StorageType);
    }

    [Fact]
    public async Task HybridFileStorage_DownloadAsync_FromCorrectStorage_Succeeds()
    {
        // Arrange
        var services = new ServiceCollection()
            .AddSaFileSystemFileStorage("fs-download", b => b
                .TempFolder(tb => tb.Options(ob => ob.Configure(x =>
                    x.RootPath = $"download_{Path.GetRandomFileName()}"))))
            .AddSaInMemoryFileStorage()
            .AddSaHybridFileStorage();

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Upload a file
        var input = new UploadFileInput { FileName = "downloadable.txt", TenantId = 1 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("share", input, stream, _cts.Token);

        // Act — download should find and retrieve from the correct storage
        byte[]? downloadedData = null;
        var downloaded = await storage.DownloadAsync(
            result.FileId,
            async (s, ct) => downloadedData = await s.ReadAllBytesAsync(ct),
            _cts.Token);

        // Assert
        Assert.True(downloaded);
        Assert.NotNull(downloadedData);
        Assert.NotEmpty(downloadedData);
    }

    [Fact]
    public async Task HybridFileStorage_DownloadAsync_ContinuesAfterNotFoundWithinTheSameType()
    {
        // Arrange — two backends of one type in one basket; a per-instance interceptor pushes
        // the upload into the second one only, so the first answers "not found" on download.
        var first = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" });
        var second = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" });

        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b
                .ConfigureStorage((_, c) => c.AddStorage(first).AddStorage(second))
                .ConfigureInterceptors((_, i) => i.AddUploadInterceptor(new BlockInstanceUploadInterceptor(first))));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        var input = new UploadFileInput { FileName = "second-only.txt", TenantId = 1 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("shared", input, stream, _cts.Token);

        // Act — the first storage returns false; the probing must continue inside "mem"
        // instead of handing the miss back to the caller.
        byte[]? downloadedData = null;
        var downloaded = await storage.DownloadAsync(
            result.FileId,
            async (s, ct) => downloadedData = await s.ReadAllBytesAsync(ct),
            _cts.Token);

        // Assert
        Assert.True(downloaded);
        Assert.NotNull(downloadedData);
        Assert.NotEmpty(downloadedData);
    }

    [Fact]
    public async Task HybridFileStorage_DeleteAsync_ContinuesAfterNotFoundWithinTheSameType()
    {
        // Arrange — the file lives only in the second storage of the type (see download above).
        var first = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" });
        var second = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" });

        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b
                .ConfigureStorage((_, c) => c.AddStorage(first).AddStorage(second))
                .ConfigureInterceptors((_, i) => i.AddUploadInterceptor(new BlockInstanceUploadInterceptor(first))));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        var input = new UploadFileInput { FileName = "second-only.txt", TenantId = 1 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("shared", input, stream, _cts.Token);

        // Act — the first storage has no such file: false must not end the delete chain.
        var deleted = await storage.DeleteAsync(result.FileId, _cts.Token);

        // Assert
        Assert.True(deleted);
        Assert.Null(await second.GetMetadataAsync(result.FileId, _cts.Token));
    }

    [Fact]
    public async Task HybridFileStorage_GetMetadataAsync_ContinuesAfterNotFoundWithinTheSameType()
    {
        // Arrange — the file lives only in the second storage of the type.
        var first = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" });
        var second = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "shared" });

        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b
                .ConfigureStorage((_, c) => c.AddStorage(first).AddStorage(second))
                .ConfigureInterceptors((_, i) => i.AddUploadInterceptor(new BlockInstanceUploadInterceptor(first))));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        var input = new UploadFileInput { FileName = "second-only.txt", TenantId = 1 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("shared", input, stream, _cts.Token);

        // Act
        var metadata = await storage.GetMetadataAsync(result.FileId, _cts.Token);

        // Assert
        Assert.NotNull(metadata);
        Assert.Equal("second-only.txt", metadata.FileName);
        Assert.Equal(InMemoryFileStorage.DefaultStorageType, metadata.StorageType);
    }

    [Fact]
    public async Task HybridFileStorage_DownloadAsync_DoesNotProbeADifferentTypeAfterNotFound()
    {
        // Arrange — a storage whose type shares the file ID prefix ("m") also recognizes the
        // file ID. After a miss in "mem" the chain must stop at the type change instead of
        // letting the other type answer.
        var mem = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "share" });
        var other = new FakeFileStorage("share", "m", hasFileOnDownload: true);

        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b.ConfigureStorage((_, c) => c.AddStorage(mem).AddStorage(other)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act
        var downloaded = await storage.DownloadAsync(
            "mem://share/1/missing.txt",
            static (_, _) => Task.CompletedTask,
            _cts.Token);

        // Assert
        Assert.False(downloaded);
        Assert.Equal(0, other.DownloadCount);
    }

    [Fact]
    public async Task HybridFileStorage_UploadAsync_UsesTheFirstStorageOfTheChain()
    {
        // Arrange — nothing fails: the file must stay on the first storage of the chain
        // rather than being probed or written further down it.
        var second = new FakeFileStorage("share", "fake");

        var services = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "share" })
            .AddSaHybridFileStorage(b => b.ConfigureStorage((_, c) => c.AddStorage(second)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync(
            "share",
            new UploadFileInput { FileName = "first.txt", TenantId = 1 },
            stream,
            _cts.Token);

        // Assert
        Assert.Equal(InMemoryFileStorage.DefaultStorageType, result.StorageType);
        Assert.Equal(0, second.UploadCount);
    }

    [Fact]
    public async Task HybridFileStorage_UploadAsync_ExceptionFailsOverToTheNextType()
    {
        // Arrange — the first storage throws (an empty file name is rejected by the in-memory
        // provider); the exception must fail over to the next storage whatever its type.
        var second = new FakeFileStorage("share", "fake");

        var services = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "share" })
            .AddSaHybridFileStorage(b => b.ConfigureStorage((_, c) => c.AddStorage(second)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync(
            "share",
            new UploadFileInput { FileName = string.Empty, TenantId = 1 },
            stream,
            _cts.Token);

        // Assert
        Assert.Equal(second.StorageType, result.StorageType);
        Assert.Equal(1, second.UploadCount);
    }

    [Fact]
    public async Task HybridFileStorage_AfterUploadFailure_DoesNotFailOverAfterWriteSucceeded()
    {
        var first = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "share" });
        var second = new FakeFileStorage("share", "fake");
        var interceptor = new ThrowingAfterUploadInterceptor();

        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b
                .ConfigureStorage((_, c) => c.AddStorage(first).AddStorage(second))
                .ConfigureInterceptors((_, i) => i.AddUploadInterceptor(interceptor)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        var input = new UploadFileInput { FileName = "written.txt", TenantId = 1 };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.UploadAsync("share", input, new MemoryStream([1, 2, 3]), _cts.Token));

        Assert.NotNull(await first.GetMetadataAsync("mem://share/1/written.txt", _cts.Token));
        Assert.Equal(0, second.UploadCount);
        Assert.Equal(0, interceptor.ErrorCalls);
    }

    [Fact]
    public async Task HybridFileStorage_AfterDownloadFailure_DoesNotInvokeConsumerAgain()
    {
        var first = new FakeFileStorage("share", "fake", hasFileOnDownload: true);
        var second = new FakeFileStorage("share", "fake", hasFileOnDownload: true);
        var interceptor = new ThrowingAfterDownloadInterceptor();
        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b
                .ConfigureStorage((_, c) => c.AddStorage(first).AddStorage(second))
                .ConfigureInterceptors((_, i) => i.AddDownloadInterceptor(interceptor)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();
        int consumerCalls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.DownloadAsync(
                "fake://share/1/file.txt",
                (_, _) =>
                {
                    consumerCalls++;
                    return Task.CompletedTask;
                },
                _cts.Token));

        Assert.Equal(1, consumerCalls);
        Assert.Equal(0, second.DownloadCount);
        Assert.Equal(0, interceptor.ErrorCalls);
    }

    [Fact]
    public async Task HybridFileStorage_CancelledToken_PropagatesTheCancellation()
    {
        // Arrange — one writable storage; the token is cancelled before the call.
        var services = new ServiceCollection()
            .AddSaInMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "share" })
            .AddSaHybridFileStorage();

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act & Assert — cancellation is not failover fuel: it must surface as the caller's
        // OperationCanceledException, not as HybridFileStorageAggregateException wrapping it
        // (the aggregate is invisible to `catch (OperationCanceledException)`).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            storage.UploadAsync(
                "share",
                new UploadFileInput { FileName = "cancelled.txt", TenantId = 1 },
                new MemoryStream([1, 2, 3]),
                cts.Token));
    }

    [Fact]
    public async Task HybridFileStorage_DeleteAsync_AllCandidatesReadOnly_ThrowsWritableException()
    {
        // Arrange — the only storage that recognizes the ID is read-only. A delete is a write,
        // so this is the same mistake an upload against a read-only chain is — not a missing
        // registration.
        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b.ConfigureStorage((_, c) =>
                c.AddStorage(new InMemoryFileStorage(
                    new InMemoryFileStorageOptions { Basket = "share", IsReadOnly = true }))));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        // Act & Assert
        await Assert.ThrowsAsync<HybridFileStorageWritableException>(() =>
            storage.DeleteAsync("mem://share/1/x.txt", _cts.Token));
    }

    [Fact]
    public async Task HybridFileStorage_DeleteAsync_ReadOnlyAndWritableChain_UsesTheWritableStorage()
    {
        // Arrange — the read-only storage comes first and recognizes the same file IDs; the
        // writable one must still receive the delete (the writability check must not reject a
        // chain that has a writable candidate).
        var readOnly = new FakeFileStorage("share", "mem", isReadOnly: true);
        var writable = new InMemoryFileStorage(new InMemoryFileStorageOptions { Basket = "share" });

        var services = new ServiceCollection()
            .AddSaHybridFileStorage(b => b.ConfigureStorage((_, c) => c.AddStorage(readOnly).AddStorage(writable)));

        using var provider = services.BuildServiceProvider();
        var storage = provider.GetRequiredService<IHybridFileStorage>();

        var input = new UploadFileInput { FileName = "deletable.txt", TenantId = 1 };
        using var stream = FixtureHelper.GetByteStream();
        var result = await storage.UploadAsync("share", input, stream, _cts.Token);

        // Act
        var deleted = await storage.DeleteAsync(result.FileId, _cts.Token);

        // Assert
        Assert.True(deleted);
        Assert.Null(await writable.GetMetadataAsync(result.FileId, _cts.Token));
    }
}

// Helper extension for reading all bytes
internal static class StreamExtensions
{
    internal static async Task<byte[]> ReadAllBytesAsync(this Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }
}

// Helper interceptor for testing
internal sealed class CountingBlockInterceptor(Action onBlock) : IUploadInterceptor
{
    public ValueTask<bool> CanUploadAsync(IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken cancellationToken)
    {
        // Block uploads to filesystem storage
        if (storage.StorageType == "fs")
        {
            onBlock();
            return ValueTask.FromResult(false);
        }
        return ValueTask.FromResult(true);
    }

    public ValueTask AfterUploadAsync(IFileStorage storage, StorageResult result, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    public ValueTask OnUploadErrorAsync(IFileStorage storage, Exception exception, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}

// Blocks uploads to one specific storage instance — lets a test place the file in the second
// backend of a chain even when both backends are of the same type.
internal sealed class BlockInstanceUploadInterceptor(IFileStorage blocked) : IUploadInterceptor
{
    public ValueTask<bool> CanUploadAsync(IFileStorage storage, UploadFileInput input, Stream fileStream, CancellationToken cancellationToken)
        => ValueTask.FromResult(!ReferenceEquals(storage, blocked));

    public ValueTask AfterUploadAsync(IFileStorage storage, StorageResult result, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;

    public ValueTask OnUploadErrorAsync(IFileStorage storage, Exception exception, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}

internal sealed class ThrowingAfterUploadInterceptor : IUploadInterceptor
{
    public int ErrorCalls { get; private set; }

    public ValueTask<bool> CanUploadAsync(
        IFileStorage storage,
        UploadFileInput input,
        Stream fileStream,
        CancellationToken cancellationToken)
        => ValueTask.FromResult(true);

    public ValueTask AfterUploadAsync(
        IFileStorage storage,
        StorageResult result,
        CancellationToken cancellationToken)
        => ValueTask.FromException(new InvalidOperationException("After-upload failed."));

    public ValueTask OnUploadErrorAsync(
        IFileStorage storage,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ErrorCalls++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class ThrowingAfterDownloadInterceptor : IDownloadInterceptor
{
    public int ErrorCalls { get; private set; }

    public ValueTask<bool> CanDownloadAsync(
        IFileStorage storage,
        string fileId,
        Func<Stream, CancellationToken, Task> loadStream,
        CancellationToken cancellationToken)
        => ValueTask.FromResult(true);

    public ValueTask AfterDownloadAsync(
        IFileStorage storage,
        string fileId,
        bool success,
        CancellationToken cancellationToken)
        => ValueTask.FromException(new InvalidOperationException("After-download failed."));

    public ValueTask OnDownloadErrorAsync(
        IFileStorage storage,
        string fileId,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ErrorCalls++;
        return ValueTask.CompletedTask;
    }
}
