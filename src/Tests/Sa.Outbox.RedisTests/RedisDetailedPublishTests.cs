using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox.Publication;
using Sa.Outbox.Redis.Commands;
using Sa.Outbox.Redis.Configuration;
using StackExchange.Redis;

namespace Sa.Outbox.RedisTests;

public sealed class RedisDetailedPublishTests(OutboxRedisFixture fixture) : IClassFixture<OutboxRedisFixture>
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServerRefusalPreservesEarlierTenantAndSkipsLaterTenant()
    {
        var services = fixture.ServiceProvider;
        var publisher = services.GetRequiredService<IOutboxMessagePublisher>();
        var database = services.GetRequiredService<IDatabase>();
        var keys = services.GetRequiredService<RedisOutboxSettings>().KeySettings;
        RedisKey Key(int id) => keys.StreamKey(id, OutboxRedisFixture.PartName, nameof(TestMessage));
        await database.StringSetAsync(Key(2), "not a stream");
        TestMessage[] messages = [new("same", 1), new("same", 2), new("same", 3), new("same", 1)];
        var results = await publisher.PublishBatchDetailedAsync(messages, m => m.Value, TestToken);
        Assert.Equal(OutboxPublishStatus.Accepted, results[0].Status);
        Assert.Equal(OutboxPublishStatus.Accepted, results[3].Status);
        Assert.Equal(2, await database.StreamLengthAsync(Key(1)));
        Assert.Equal(OutboxPublishStatus.Rejected, results[1].Status);
        Assert.Equal(OutboxRejectionReason.StorageRejected, results[1].Reason);
        Assert.IsType<RedisServerException>(results[1].Error);
        Assert.Equal(OutboxRejectionReason.NotAttempted, results[2].Reason);
        Assert.False(await database.KeyExistsAsync(Key(3)));
    }

    [Fact]
    public void MixedPipelineTracksEachAcknowledgementSeparately()
    {
        var refusal = new RedisServerException(default, CommandFlags.None, "WRONGTYPE");
        var disconnect = new IOException();
        var results = PublishMessagesCommand.ReadOutcomes(
            [Task.CompletedTask, Task.FromException(refusal), Task.FromException(disconnect)], refusal);
        Assert.Equal(OutboxPublishStatus.Accepted, results[0].Status);
        Assert.Equal(OutboxRejectionReason.StorageRejected, results[1].Reason);
        Assert.Same(refusal, results[1].Error);
        Assert.Equal(OutboxPublishStatus.Unknown, results[2].Status);
        Assert.Null(results[2].Reason);
        Assert.Same(disconnect, results[2].Error);
    }
}
