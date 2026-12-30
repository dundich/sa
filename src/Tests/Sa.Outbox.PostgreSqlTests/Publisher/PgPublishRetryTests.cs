using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox.Exceptions;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.Publication;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Sa.Outbox.PostgreSqlTests.Publisher;

public sealed class PgPublishRetryTests(PgDataSourceFixture fixture) : IClassFixture<PgDataSourceFixture>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DroppedReply_RetriesOnlyBeforeCommit(bool detailed, bool afterCommit)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var target = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        var local = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            SslMode = SslMode.Disable,
            MaxPoolSize = 1
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSaOutboxUsingPostgreSql(builder => builder
            .WithDataSource(b => b.Options(o => o.Configure(s => s.ConnectionString = local.ConnectionString)))
            .WithMessageSerializer(_ => OutboxMessageSerializer.Instance));
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IOutboxMessagePublisher>();
        int tenant = 100 + (detailed ? 2 : 0) + (afterCommit ? 1 : 0);
        TestMessage[] messages = [new() { PayloadId = "first", TenantId = tenant }, new() { PayloadId = "second", TenantId = tenant }];
        var relay = RelayAsync(listener, target, afterCommit, token);
        try
        {
            if (detailed)
            {
                var results = await publisher.PublishBatchDetailedAsync(messages, tenant, token);
                Assert.Equal(2, results.Length);
                Assert.All(results, row => Assert.Equal(afterCommit ? OutboxPublishStatus.Unknown : OutboxPublishStatus.Accepted, row.Status));
            }
            else if (afterCommit)
            {
                var error = await Assert.ThrowsAsync<OutboxPublishException>(() => publisher.PublishBatchAsync(messages, tenant, token).AsTask());
                Assert.IsAssignableFrom<NpgsqlException>(error.InnerException);
            }
            else
            {
                Assert.Equal(2UL, await publisher.PublishBatchAsync(messages, tenant, token));
            }

            var sql = $"SELECT count(*) FROM outbox__msg$ WHERE tenant_id={tenant}";
            Assert.Equal(2L, await fixture.DataSource.ExecuteReaderFirstAsync<long>(sql, token));
        }
        finally
        {
            await timeout.CancelAsync();
            Assert.True(await relay, "Expected to drop exactly one reply.");
        }
    }

    // One pooled connection. After the first disconnection allow the real retry to reconnect.
    private static async Task<bool> RelayAsync(
        TcpListener listener, NpgsqlConnectionStringBuilder target, bool afterCommit, CancellationToken cancellationToken)
    {
        bool dropped = false;
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                using var server = new TcpClient();
                await server.ConnectAsync(target.Host!, target.Port, cancellationToken);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var upload = client.GetStream().CopyToAsync(server.GetStream(), stop.Token);
                try
                {
                    dropped |= await ForwardRepliesAsync(server.GetStream(), client.GetStream(), !dropped, afterCommit, stop.Token);
                }
                finally
                {
                    await stop.CancelAsync();
                    try { await upload; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return dropped;
        }
    }

    private static async Task<bool> ForwardRepliesAsync(
        NetworkStream server, NetworkStream client, bool inject, bool afterCommit, CancellationToken cancellationToken)
    {
        // PostgreSQL CommandComplete frames carry a zero-terminated command tag.
        byte[] header = new byte[5];
        bool copied = false;
        while (await server.ReadAtLeastAsync(header, header.Length, false, cancellationToken) == header.Length)
        {
            byte[] body = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)) - 4];
            await server.ReadExactlyAsync(body, cancellationToken);
            if (inject && header[0] == 'C')
            {
                if (body.AsSpan().StartsWith("COPY "u8))
                {
                    if (!afterCommit) return true;
                    copied = true;
                }
                else if (copied && body.AsSpan().SequenceEqual("COMMIT\0"u8))
                {
                    return true;
                }
            }
            await client.WriteAsync(header, cancellationToken);
            await client.WriteAsync(body, cancellationToken);
        }
        return false;
    }
}
