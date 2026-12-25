using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.Publication;
using Sa.Outbox.Telemetry;
using System.Diagnostics;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

public sealed class HttpTraceTests(HttpTraceTests.Fixture fixture) : IClassFixture<HttpTraceTests.Fixture>
{
    public sealed class Fixture : OutboxPostgreSqlFixture<IOutboxDeliveryManager>
    {
        public Fixture()
        {
            Services.AddSaOutbox(builder => builder
                .AddMetadata<TestMessage>("root_1", static m => m.PayloadId)
                .WithTenants((_, tenants) => tenants.WithTenantIds(1, 2)));
        }
    }

    [Fact]
    public async Task HttpPublish_RentConsumeRepublish_PreservesSpanHierarchy()
    {
        var ct = TestContext.Current.CancellationToken;
        var publisher = fixture.ServiceProvider.GetRequiredService<IOutboxMessagePublisher>();
        var telemetry = fixture.ServiceProvider.GetRequiredService<OutboxTelemetry>();
        List<Activity> spans = [];
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == telemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a => spans.Add(a),
        };
        ActivitySource.AddActivityListener(listener);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapPost("/publish", async (HttpContext http) =>
        {
            await publisher.PublishAsync(Message(1), 1, http.RequestAborted);
            await http.Response.WriteAsync(TestValue.Required(Activity.Current).SpanId.ToHexString(), http.RequestAborted);
        });
        await app.StartAsync(ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var trace = ActivityTraceId.CreateRandom();
        client.DefaultRequestHeaders.Add("traceparent", $"00-{trace}-0123456789abcdef-01");
        using var response = await client.PostAsync("/publish", null, ct);
        response.EnsureSuccessStatusCode();
        string requestSpan = await response.Content.ReadAsStringAsync(ct);
        await app.StopAsync(ct);

        var first = Assert.Single(spans, a => a.Kind == ActivityKind.Producer);
        Assert.Equal(trace, first.TraceId);
        Assert.Equal(requestSpan, first.ParentSpanId.ToHexString());
        var message = await Rent(1, ct);
        using var consumer = telemetry.StartConsume(message);
        Assert.NotNull(consumer);
        Assert.Equal(first.SpanId, consumer.ParentSpanId);
        Assert.Equal(trace, consumer.TraceId);
        await publisher.PublishAsync(Message(2), 2, ct);
        var second = spans.Last(a => a.Kind == ActivityKind.Producer);
        Assert.Equal(consumer.SpanId, second.ParentSpanId);
        var next = await Rent(2, ct);
        using var downstream = telemetry.StartConsume(next);
        Assert.NotNull(downstream);
        Assert.Equal(second.SpanId, downstream.ParentSpanId);
        Assert.Equal(trace, downstream.TraceId);
    }

    private static TestMessage Message(int tenant) => new()
    {
        TenantId = tenant,
        PayloadId = $"trace-{tenant}",
        Content = "trace"
    };

    private async Task<IOutboxContextOperations<TestMessage>> Rent(int tenant, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var filter = new OutboxMessageFilter
        {
            TransactId = Guid.CreateVersion7().ToString("N"),
            ConsumerGroupId = "trace-group",
            PayloadType = nameof(TestMessage),
            TenantId = tenant,
            Part = "root_1",
            FromDate = now.AddDays(-1),
            ToDate = now,
            NowDate = now
        };
        var buffer = new IOutboxContextOperations<TestMessage>[1];
        Assert.Equal(1, await fixture.Sub.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, ct));
        return buffer[0];
    }
}
