using Sa.Data.S3.Utils;
using System.Net;

namespace Sa.Data.S3Tests.Utils;

public sealed class ErrorResponseTests
{
    [Fact]
    public async Task CancellationDuringDiagnosticsPreservesTokenAndDisposesResponse()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var body = new BrokenBody(source);
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StreamContent(body) };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Errors.UnexpectedResultAsync(response, source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => response.Content.ReadAsStream(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BrokenDiagnosticsPreserveHttpStatus()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StreamContent(new BrokenBody(null)) };
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Errors.UnexpectedResultAsync(response, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    private sealed class BrokenBody(CancellationTokenSource? source) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            source?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException();
        }
    }
}
