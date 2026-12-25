using Microsoft.Extensions.DependencyInjection;
using Sa.Data.S3;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.S3;
using System.Net;
using static Sa.HybridFileStorage.StoragePermissions;

namespace Sa.HybridFileStorage.S3Tests;

public sealed class AccessTransferTests
{
    internal sealed class Policy : IStorageAuthorization, IStorageAudit, ITenantContext
    {
        public int TenantId => 42;
        public List<StorageAuditEvent> Events { get; } = [];
        public void Record(StorageAuditEvent entry) => Events.Add(entry);
        public ValueTask<bool> AuthorizeAsync(StorageAccessRule rule, StorageAccessLimits limits, CancellationToken cancellationToken)
            => ValueTask.FromResult(true);
    }

    private sealed class Progress(Action<TransferProgress> report) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => report(value);
    }

    private sealed class Handler : HttpMessageHandler
    {
        public long Size { get; init; } = 3;
        public int Copies { get; private set; }
        public bool Deleted { get; private set; }
        public bool Rejected { get; init; }
        public bool Conflict { get; init; }
        public bool Completed { get; private set; }
        public bool Aborted { get; private set; }
        public Action? OnCopy { get; set; }
        public Action? OnDelete { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = TestValue.Required(request.RequestUri);
            if (request.Method == HttpMethod.Head)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content.Headers.ContentLength = Size;
                response.Headers.ETag = new("\"version\"");
                return Task.FromResult(response);
            }
            if (request.Method == HttpMethod.Delete)
            {
                if (uri.Query.Contains("uploadId=", StringComparison.Ordinal))
                {
                    Aborted = true;
                    return Reply(HttpStatusCode.NoContent);
                }
                Assert.Equal("/bucket/docs/42/reports/a.txt", uri.AbsolutePath);
                Assert.Equal("\"version\"", Assert.Single(request.Headers.IfMatch).Tag);
                Assert.Contains("if-match", request.Headers.GetValues("Authorization").Single());
                Deleted = true;
                OnDelete?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                return Reply(Rejected ? HttpStatusCode.PreconditionFailed : HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post)
            {
                if (uri.Query == "?uploads")
                    return Reply(HttpStatusCode.OK, "<InitiateMultipartUploadResult><UploadId>id</UploadId></InitiateMultipartUploadResult>");
                Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                Completed = true;
                return Reply(HttpStatusCode.OK, "<CompleteMultipartUploadResult/>");
            }
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal("/bucket/docs/100/reports/a.txt", uri.AbsolutePath);
            Assert.Equal("/bucket/docs/42/reports/a.txt", request.Headers.GetValues("x-amz-copy-source").Single());
            Assert.Equal("\"version\"", request.Headers.GetValues("x-amz-copy-source-if-match").Single());
            Copies++;
            OnCopy?.Invoke();
            if (uri.Query.Contains("partNumber=", StringComparison.Ordinal))
                return Reply(HttpStatusCode.OK, "<CopyPartResult><ETag>part</ETag></CopyPartResult>");
            Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
            Assert.Contains("if-none-match", request.Headers.GetValues("Authorization").Single());
            if (Conflict) return Reply(HttpStatusCode.PreconditionFailed);
            return Reply(HttpStatusCode.OK, "<CopyObjectResult><ETag>new</ETag></CopyObjectResult>");
        }

        private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string xml = "")
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(xml) });
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static FileId Id => FileId.Parse("s3://docs/42/reports/a.txt");
    private readonly Policy _policy = new();

    private ServiceProvider Create(Handler handler, bool writes = true, bool delete = true)
    {
        var settings = new S3FileStorageOptions
        {
            Endpoint = "https://example.test",
            Basket = "docs",
            Bucket = "bucket",
            AccessKey = "test",
            SecretKey = "test",
            SupportsConditionalWrites = writes,
            SupportsConditionalDelete = delete
        };
        return new ServiceCollection()
            .AddSingleton<ITenantContext>(_policy)
            .AddSingleton<IStorageAudit>(_policy)
            .AddSingleton<IStorageAuthorization>(_policy)
            .AddSingleton(_ => new S3BucketClient(new HttpClient(handler), settings))
            .AddSingleton<IFileStorage>(s => new S3FileStorage(s.GetRequiredService<S3BucketClient>(), settings))
            .AddSaHybridFileStorage(b => b.UseTenancy(TenantMode.StrictMultiTenant).EnableAccess())
            .BuildServiceProvider(validateScopes: true);
    }

    private static StorageAccessRequest Request(long bytes = 3) => new StorageAccessRequest()
        .ForTenant(42, Read | Delete, "docs", "reports", [".txt"])
        .ForTenant(100, CreateOnly, "docs", "reports", [".txt"])
        .WithLimits(bytes);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MoveUsesConditionalDeleteAndKeepsCommittedCopyOnFailure(bool rejected)
    {
        using var handler = new Handler { Rejected = rejected };
        await using var root = Create(handler);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(), TestToken);
        var task = access.MoveToTenantAsync(Id, 100, "docs", TestToken);
        if (rejected)
        {
            var error = await Assert.ThrowsAsync<IOException>(() => task);
            var copy = Assert.IsType<StorageResult>(error.Data["Destination"]);
            Assert.Equal(100, copy.Id.TenantId);
            Assert.Null(copy.DownloadUrl);
        }
        else
        {
            Assert.True((await task).SourceDeleted);
        }
        Assert.Equal(1, handler.Copies);
        Assert.True(handler.Deleted);
        Assert.Equal(new StorageAccessUsage(3, 3, 1, null), access.Usage);
        Assert.Contains(_policy.Events, e => e.Operation == "delete" && e.Outcome ==
            (rejected ? StorageAuditOutcome.Failed : StorageAuditOutcome.Succeeded));
    }

    [Fact]
    public async Task ConflictLeavesSourceAndBudgetUntouched()
    {
        using var handler = new Handler { Conflict = true };
        await using var root = Create(handler);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(), TestToken);
        await Assert.ThrowsAsync<IOException>(() => access.MoveToTenantAsync(Id, 100, "docs", TestToken));
        Assert.False(handler.Deleted);
        Assert.Equal(new StorageAccessUsage(0, 0, 1, null), access.Usage);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task UnsupportedConditionsFailBeforeCopy(bool writes, bool delete)
    {
        using var handler = new Handler();
        await using var root = Create(handler, writes, delete);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(), TestToken);
        await Assert.ThrowsAsync<NotSupportedException>(() => access.MoveToTenantAsync(Id, 100, "docs", TestToken));
        Assert.Equal(0, handler.Copies);
        Assert.False(handler.Deleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultipartReportsProgressAndAbortsOnCancellation(bool cancel)
    {
        using var handler = new Handler { Size = (5L << 30) + 1 };
        await using var root = Create(handler);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(handler.Size), TestToken);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var source = access.ForTenant(42).GetBasket("docs").File(Id.FileName);
        var target = access.ForTenant(100).GetBasket("docs").File(Id.FileName);
        var reports = new List<TransferProgress>();
        var options = new TransferOptions
        {
            ProgressInterval = TimeSpan.Zero,
            Progress = new Progress(p =>
            {
                reports.Add(p);
                if (cancel && p.TransferredBytes > 0) stop.Cancel();
            })
        };
        var task = source.CopyToAsync(target, options, stop.Token);
        if (cancel)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(stop.Token, error.CancellationToken);
            Assert.Equal(1, handler.Copies);
            Assert.Equal(0, access.Usage.BytesWritten);
        }
        else
        {
            Assert.Equal(handler.Size, (await task).BytesTransferred);
            Assert.Equal(81, handler.Copies);
            Assert.Equal(100, reports[^1].Percent);
            Assert.Equal(handler.Size, access.Usage.BytesRead);
        }
        Assert.Contains(reports, p => p.Percent is > 0 and < 100);
        Assert.Equal(cancel, handler.Aborted);
        Assert.Equal(!cancel, handler.Completed);
        Assert.False(handler.Deleted);
    }

    [Fact]
    public async Task RevocationAfterCopyPreventsDelete()
    {
        using var handler = new Handler();
        await using var root = Create(handler);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(), TestToken);
        handler.OnCopy = () => access.DisposeAsync().GetAwaiter().GetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => access.MoveToTenantAsync(Id, 100, "docs", TestToken));
        Assert.Equal(1, handler.Copies);
        Assert.False(handler.Deleted);
    }

    [Fact]
    public async Task CancellationDuringDeleteReturnsCommittedDestination()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        using var handler = new Handler { OnDelete = stop.Cancel };
        await using var root = Create(handler);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(), TestToken);
        var from = access.ForTenant(42).GetBasket("docs").File(Id.FileName);
        var to = access.ForTenant(100).GetBasket("docs").File(Id.FileName);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => from.MoveToAsync(to, new TransferOptions(), stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(100, Assert.IsType<StorageResult>(error.Data["Destination"]).Id.TenantId);
        Assert.Equal(3, access.Usage.BytesWritten);
    }

    [Fact]
    public async Task BudgetAndAtomicityRejectBeforeS3Copy()
    {
        using var handler = new Handler();
        await using var root = Create(handler);
        await using var scope = root.CreateAsyncScope();
        await using var access = await scope.ServiceProvider.GetRequiredService<IStorageAccessFactory>().CreateAsync(Request(2), TestToken);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.CopyToTenantAsync(Id, 100, "docs", TestToken));
        var from = access.ForTenant(42).GetBasket("docs").File(Id.FileName);
        var to = access.ForTenant(100).GetBasket("docs").File(Id.FileName);
        await Assert.ThrowsAsync<NotSupportedException>(() => from.MoveToAsync(to, new TransferOptions { RequireUnchangedSource = true }, TestToken));
        Assert.Equal(0, handler.Copies);
        Assert.False(handler.Deleted);
    }
}
