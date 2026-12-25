using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.IdGen;
using Sa.Outbox.Metadata;
using Sa.Outbox.Publication;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.Tests;

public partial class OutboxTelemetryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HttpRequest_PropagatesTraceToSingleAndBatch(bool incomingTrace)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/publish", async (HttpContext http) =>
        {
            var writer = new CapturingWriter();
            var publisher = CreatePublisher(writer, telemetry: null);
            string expected = TestValue.Required(Activity.Current).TraceId.ToHexString();
            await publisher.PublishAsync("single", 1, cancellationToken: http.RequestAborted);
            await publisher.PublishBatchAsync(["a", "b"], 1, cancellationToken: http.RequestAborted);
            Assert.All(writer.Seen, item => Assert.Equal(expected, item.TraceId.ToString("N")));
            await http.Response.WriteAsync(expected, http.RequestAborted);
        });
        await app.StartAsync(TestToken);
        var addresses = TestValue.Required(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>());
        using var client = new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) };
        // Independent simultaneous requests must retain their own execution context.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(async index =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/publish");
            string trace = ActivityTraceId.CreateRandom().ToHexString();
            if (incomingTrace)
                request.Headers.Add("traceparent", $"00-{trace}-0123456789abcdef-01");
            using var response = await client.SendAsync(request, TestToken);
            response.EnsureSuccessStatusCode();
            string actual = await response.Content.ReadAsStringAsync(TestToken);
            Assert.True(OutboxTraceIds.TryFromHex(actual, out Guid parsed));
            Assert.NotEqual(Guid.Empty, parsed);
            if (incomingTrace)
                Assert.Equal(trace, actual);
        }));
        await app.StopAsync(TestToken);
    }

    [Fact]
    public async Task ExplicitBatchTrace_SkipsResolverAcrossChunksAndTenants()
    {
        var metadata = new MetadataConfiguration();
        metadata.AddMetadata<string>("orders", getTraceId: _ => throw new InvalidOperationException("must not run"));
        var writer = new CapturingWriter();
        IOutboxMessagePublisher publisher = new OutboxMessagePublisher(
            TimeProvider.System, new OutboxIdGenerator(), writer,
            new OutboxPublishSettings { MaxBatchSize = 1 }, metadata);
        Guid trace = Guid.CreateVersion7();
        ulong count = await publisher.PublishBatchAsync(
            new[] { "a", "bb", "c" }, static m => m.Length,
            new OutboxPublishOptions(TraceId: trace), TestToken);
        Assert.Equal(3UL, count);
        Assert.Equal(3, writer.Seen.Count);
        Assert.All(writer.Seen, item => Assert.Equal(trace, item.TraceId));
    }
}
