using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Sa.Data.PostgreSql.Fixture;
using Sa.Outbox;
using Sa.Outbox.Delivery;
using Sa.Outbox.PlugServices;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.PostgreSql.Commands;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Poison;
using Sa.Outbox.PostgreSql.Tracking;
using Sa.Outbox.Telemetry;
using System.Diagnostics.Metrics;
using System.Text.Json;

namespace Sa.Outbox.PostgreSqlTests.Delivery;

/// <summary>
/// Deserialization failures on the rent path: the task is finalized with a delivery-log entry,
/// poison-handler action controls __error$, and a failure of the handler or the context factory
/// never turns into a silently truncated batch.
/// </summary>
public class DeliveryMalformedPayloadTests(DeliveryMalformedPayloadTests.Fixture fixture)
    : IClassFixture<DeliveryMalformedPayloadTests.Fixture>
{
    private const int TenantId = 1;
    private const string Group = "malformed";
    private const string Part = "part";

    public sealed class Fixture : PgDataSourceFixture
    {
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JsonNullIsPoisonAndHealthyNeighborStillCompletes(bool custom)
    {
        var now = DateTimeOffset.UtcNow;
        var handler = custom ? new RecordingPgPoisonHandler() : null;
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString,
            custom ? "json_null_custom" : "json_null_default", new FixedTimeProvider(now), handler);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(provider,
            [new TestMessage { PayloadId = "bad" }, new TestMessage { PayloadId = "good" }],
            m => m.PayloadId, TenantId, Part, now.AddMinutes(-1), Ct);
        await CorruptPayloadAsync(tables, "bad", "null"u8.ToArray());

        var filter = TestOutboxHost.Filter(Group, "json-null", now);
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[2];
        Assert.Equal(1, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct));
        Assert.Equal("good", buffer[0].Payload.PayloadId);
        Assert.Null(buffer[1]);
        buffer[0].Ok();
        Assert.Equal(1, await manager.ReturnDelivery<TestMessage>(buffer.AsMemory(0, 1), filter, Ct));
        var task = await ReadMalformedTaskAsync(tables, "bad");
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, task.Status);
        Assert.True(task.ErrorId > 0);
        if (handler is not null)
        {
            var bad = Assert.Single(handler.Messages);
            Assert.Equal("bad", bad.PayloadId);
            Assert.Equal("null"u8.ToArray(), bad.Payload.ToArray());
            Assert.IsType<InvalidDataException>(bad.Exception);
        }
    }

    [Theory]
    [InlineData("default", false, false)]
    [InlineData("handled", true, false)]
    [InlineData("stolen", true, true)]
    public async Task DeadMetric_OnlyCountsConfirmedMalformedTasks(string suffix, bool custom, bool steal)
    {
        string group = $"metric_{suffix}";
        var now = DateTimeOffset.UtcNow;
        var handler = custom ? new BlockingHandler() : null;
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, group, new FixedTimeProvider(now), handler);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(provider, [new TestMessage { PayloadId = "bad" }],
            m => m.PayloadId, TenantId, Part, now.AddMinutes(-1), Ct);
        await CorruptPayloadAsync(tables, "bad", "}"u8.ToArray());

        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == OutboxMetrics.DeliveredInstrumentName) current.EnableMeasurementEvents(instrument);
        };
        var recorded = new List<(long Count, object? Provider, object? Outcome)>();
        listener.SetMeasurementEventCallback<long>((_, count, tags, _) =>
        {
            var values = tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value);
            if (Equals(values["outbox.consumer_group"], group))
                recorded.Add((count, values["outbox.provider"], values["outbox.outcome"]));
        });
        listener.Start();

        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var rent = manager.RentDelivery<TestMessage>(new IOutboxContextOperations<TestMessage>[1],
            TimeSpan.FromSeconds(30), TestOutboxHost.Filter(group, "metric", now), Ct);
        if (handler is not null)
        {
            try
            {
                await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
                if (steal)
                {
                    await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                    await connection.OpenAsync(Ct);
                    await using var command = new NpgsqlCommand(
                        $"UPDATE {tables.GetQualifiedTaskTableName()} SET {tables.TaskQueue.Fields.TaskTransactId}='other'",
                        connection);
                    Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
                }
            }
            finally
            {
                handler.Release.TrySetResult();
            }
        }

        Assert.Equal(0, await rent);
        var task = await ReadMalformedTaskAsync(tables, "bad");
        Assert.Equal(steal ? DeliveryStatusCode.Processing : DeliveryStatusCode.MaximumAttemptsError, task.Status);
        if (steal) Assert.Empty(recorded);
        else Assert.Equal((1L, OutboxScope.DefaultKey, "dead"), Assert.Single(recorded));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rent_OnlyBuffersPayloadForCustomPoisonHandler(bool custom)
    {
        DateTimeOffset now = new(2026, 5, 6, 12, 0, 0, TimeSpan.Zero);
        var serializer = new StreamProbe();
        var handler = custom ? new RecordingPgPoisonHandler() : null;
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString,
            custom ? "rent_buffered" : "rent_streamed", new FixedTimeProvider(now), handler, serializer: serializer);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        string content = new('x', 100_000);
        await TestOutboxHost.PublishAsync(provider,
            [new TestMessage { PayloadId = "bad" }, new TestMessage { PayloadId = "good", Content = content }],
            m => m.PayloadId, TenantId, Part, now.AddMinutes(-1), Ct);
        byte[] bad = "}"u8.ToArray();
        await CorruptPayloadAsync(tables, "bad", bad);

        var buffer = new IOutboxContextOperations<TestMessage>[2];
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        int rented = await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30),
            TestOutboxHost.Filter(Group, "stream", now), Ct);
        Assert.Equal(1, rented);
        Assert.Equal(content, buffer[0].Payload.Content);
        Assert.Equal([custom, custom], serializer.Buffered);
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, (await ReadMalformedTaskAsync(tables, "bad")).Status);
        if (handler is not null)
            Assert.Equal(bad, Assert.Single(handler.Messages).Payload.ToArray());
    }

    private sealed class StreamProbe : Sa.Outbox.Serialization.IOutboxMessageSerializer
    {
        public List<bool> Buffered { get; } = [];

        public T? Deserialize<T>(Stream stream)
        {
            Buffered.Add(stream is MemoryStream);
            return OutboxMessageSerializer.Instance.Deserialize<T>(stream);
        }

        public void Serialize<T>(Stream stream, T value) => OutboxMessageSerializer.Instance.Serialize(stream, value);
    }

    [Fact]
    public async Task DefaultAction_FreshSchema_FinalizesTaskWithLogAndError()
    {
        DateTimeOffset now = new(2026, 5, 6, 13, 45, 30, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var handler = new RecordingPgPoisonHandler();
        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString, "malformed_default", clock, handler);

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();
        DateTimeOffset createdAt = now.AddMinutes(-1);
        Guid badTraceId = Guid.CreateVersion7();

        await TestOutboxHost.PublishAsync(
            provider,
            [
                new TestMessage { PayloadId = "bad", Content = "corrupt", TenantId = TenantId },
                new TestMessage { PayloadId = "good", Content = "healthy", TenantId = TenantId },
            ],
            message => message.PayloadId,
            TenantId,
            Part,
            createdAt,
            Ct,
            traceId: message => message.PayloadId == "bad" ? badTraceId : Guid.CreateVersion7());

        await CorruptPayloadAsync(tables, "bad", "}"u8.ToArray());

        OutboxMessageFilter filter = TestOutboxHost.Filter(Group, "tx-default", now);
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[2];

        int rented = await manager.RentDelivery<TestMessage>(
            buffer, TimeSpan.FromSeconds(30), filter, Ct);

        // The healthy message still reaches the caller; the poison row lives in `failures` and is
        // finalized by the manager after the rent statement produced the healthy suffix.
        Assert.Equal(1, rented);
        Assert.Equal("good", buffer[0].Payload.PayloadId);

        PgOutboxPoisonMessage poisoned = Assert.Single(handler.Messages);
        Assert.Equal("bad", poisoned.PayloadId);
        Assert.Equal(typeof(TestMessage).FullName, poisoned.PayloadType);
        Assert.Equal(Group, poisoned.ConsumerGroup);
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, poisoned.StatusCode);
        Assert.Equal(1, poisoned.Attempt);
        Assert.Equal("}"u8.ToArray(), poisoned.Payload.ToArray());
        Assert.IsType<JsonException>(poisoned.Exception);
        Assert.True(poisoned.TaskId > 0);
        Assert.Equal(badTraceId, poisoned.TraceId);

        TaskRow task = await ReadMalformedTaskAsync(tables, "bad");
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, task.Status);
        Assert.Equal(1, task.Attempt);
        Assert.Equal(now.ToUnixTimeSeconds(), task.DeliveryCreatedAt);
        Assert.True(task.DeliveryId > 0);
        Assert.True(task.ErrorId > 0);
        Assert.Equal(poisoned.TaskId, task.TaskId);

        long errorRows = await ScalarAsync<long>(
            $"""
            SELECT COUNT(*)
            FROM {tables.GetQualifiedErrorTableName()}
            WHERE {tables.Error.Fields.ErrorId}=@error_id
              AND {tables.Error.Fields.ErrorCreatedAt}=@error_day
              AND {tables.Error.Fields.ErrorType}=@error_type
              AND {tables.Error.Fields.ErrorMessage} LIKE '%invalid%'
            """,
            new NpgsqlParameter("error_id", task.ErrorId),
            new NpgsqlParameter("error_day", new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).ToUnixTimeSeconds()),
            new NpgsqlParameter("error_type", nameof(JsonException)));
        Assert.Equal(1, errorRows);

        DeliveryRow delivery = await ReadDeliveryAsync(tables, task.TaskId);
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, delivery.Status);
        Assert.Equal(now.ToUnixTimeSeconds(), delivery.CreatedAt);
        Assert.Equal("tx-default", delivery.TransactId);
        Assert.Equal(task.ErrorId, delivery.ErrorId);

        IReadOnlyList<PgOutboxDeliveryAttempt> history = await provider
            .GetRequiredService<IPgOutboxMessageTracker>()
            .GetHistoryAsync("bad", TenantId, consumerGroup: Group, cancellationToken: Ct);

        PgOutboxDeliveryAttempt attempt = Assert.Single(history);
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, attempt.StatusCode);
        Assert.Equal(now.ToUnixTimeSeconds(), attempt.CreatedAt.ToUnixTimeSeconds());
        Assert.Equal("JsonException", attempt.ErrorType);
        Assert.Contains("invalid", attempt.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HandledAction_FreshSchema_DoesNotCreateOrReferenceErrorTable()
    {
        DateTimeOffset now = new(2026, 5, 6, 14, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var handler = new RecordingPgPoisonHandler { Result = PgOutboxPoisonAction.Handled };
        // A full migration creates the error table itself. Exercise lazy creation by the handler alone.
        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString, "malformed_handled", clock, handler, automaticMigration: false);

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();

        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "bad", Content = "corrupt", TenantId = TenantId }],
            message => message.PayloadId,
            TenantId,
            Part,
            now.AddMinutes(-1),
            Ct);

        await CorruptPayloadAsync(tables, "bad", "["u8.ToArray());

        OutboxMessageFilter filter = TestOutboxHost.Filter(Group, "tx-handled", now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];

        int rented = await provider
            .GetRequiredService<IOutboxDeliveryManager>()
            .RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct);

        Assert.Equal(0, rented);
        Assert.Single(handler.Messages);

        TaskRow task = await ReadMalformedTaskAsync(tables, "bad");
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, task.Status);
        Assert.Equal(1, task.Attempt);
        Assert.Equal(0, task.ErrorId);
        Assert.True(task.DeliveryId > 0);
        Assert.Equal(now.ToUnixTimeSeconds(), task.DeliveryCreatedAt);

        Assert.False(await TableExistsAsync("malformed_handled", tables.Error.TableName));

        // The statement itself must not mention the error table under Handled: a WHERE-guard is not
        // enough because PostgreSQL resolves every relation in the statement during parsing.
        var sql = new Sa.Outbox.PostgreSql.SqlBuilder.SqlOutboxBuilder(tables);
        Assert.DoesNotContain(tables.Error.TableName, sql.SqlFailRentedTaskHandled, StringComparison.Ordinal);

        DeliveryRow delivery = await ReadDeliveryAsync(tables, task.TaskId);
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, delivery.Status);
        Assert.Equal(0, delivery.ErrorId);

        IReadOnlyList<PgOutboxDeliveryAttempt> history = await provider
            .GetRequiredService<IPgOutboxMessageTracker>()
            .GetHistoryAsync("bad", TenantId, consumerGroup: Group, cancellationToken: Ct);

        PgOutboxDeliveryAttempt attempt = Assert.Single(history);
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, attempt.StatusCode);
        Assert.Null(attempt.ErrorType);
        Assert.Null(attempt.ErrorMessage);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PoisonTimeout_OnlyCallerCancellationStopsRent(bool finalization, bool cancelCaller)
    {
        DateTimeOffset now = new(2026, 5, 6, 15, 0, 0, TimeSpan.Zero);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var timeout = new LocalTimeout(cancelCaller ? caller : null);
        string schema = $"timeout_{(finalization ? "write" : "handler")}_{(cancelCaller ? "cancel" : "local")}";
        await using var provider = TestOutboxHost.Build(
            fixture.ConnectionString, schema, new FixedTimeProvider(now),
            poisonHandler: finalization ? new RecordingPgPoisonHandler() : timeout,
            failRentedCommand: finalization ? timeout : null);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(provider,
            [
                new TestMessage { PayloadId = "bad", Content = "corrupt", TenantId = TenantId },
                new TestMessage { PayloadId = "good", Content = "healthy", TenantId = TenantId },
            ], m => m.PayloadId, TenantId, Part, now.AddMinutes(-1), Ct);
        await CorruptPayloadAsync(tables, "bad", "}"u8.ToArray());

        var buffer = new IOutboxContextOperations<TestMessage>[2];
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        Task<int> Rent() => manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30),
            TestOutboxHost.Filter(Group, "tx-timeout", now), caller.Token);

        if (cancelCaller)
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(Rent);
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        else
        {
            Assert.Equal(1, await Rent());
            Assert.Equal("good", buffer[0].Payload.PayloadId);
            var renewal = Assert.IsAssignableFrom<IBatchLeaseRenewer>(manager);
            Assert.Equal(1, await renewal.RenewBatchAsync<TestMessage>(buffer.AsMemory(0, 1),
                TimeSpan.FromSeconds(30), TestOutboxHost.Filter(Group, "tx-timeout", now), caller.Token));
        }

        Assert.True(timeout.Called);
        Assert.Equal(DeliveryStatusCode.Processing, (await ReadMalformedTaskAsync(tables, "bad")).Status);
    }

    private sealed class LocalTimeout(CancellationTokenSource? caller) : IPgOutboxPoisonHandler, IFailRentedCommand
    {
        public bool Called { get; private set; }

        public ValueTask<PgOutboxPoisonAction> HandleAsync(PgOutboxPoisonMessage message, CancellationToken cancellationToken)
            => new(FailAsync<PgOutboxPoisonAction>());

        public Task<int> ExecuteAsync(RentFailure failure, bool persistError, OutboxMessageFilter filter,
            CancellationToken cancellationToken) => FailAsync<int>();

        private async Task<T> FailAsync<T>()
        {
            Called = true;
            if (caller is not null) await caller.CancelAsync();
            throw new TaskCanceledException("Local timeout", null, new CancellationToken(canceled: true));
        }
    }

    [Fact]
    public async Task ThrowingHandler_LeavesTaskProcessingForRetry()
    {
        DateTimeOffset now = new(2026, 5, 6, 15, 0, 0, TimeSpan.Zero);
        var handler = new ThrowingPoisonHandler();
        // A full migration creates the error table itself. Exercise lazy creation by the handler alone.
        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString, "malformed_handler_throw", new FixedTimeProvider(now), handler, automaticMigration: false);

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();

        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "bad", Content = "corrupt", TenantId = TenantId }],
            message => message.PayloadId,
            TenantId,
            Part,
            now.AddMinutes(-1),
            Ct);

        await CorruptPayloadAsync(tables, "bad", "}"u8.ToArray());

        OutboxMessageFilter filter = TestOutboxHost.Filter(Group, "tx-throw", now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];

        int rented = await provider
            .GetRequiredService<IOutboxDeliveryManager>()
            .RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct);

        Assert.Equal(0, rented);
        Assert.Equal(1, handler.Calls);

        TaskRow task = await ReadMalformedTaskAsync(tables, "bad");
        Assert.Equal(DeliveryStatusCode.Processing, task.Status);
        Assert.Equal(0, task.Attempt);
        Assert.Equal(0, task.DeliveryId);
        Assert.Equal(0, task.ErrorId);

        // The handler threw before the terminal command ran, so neither lazily created log table
        // was touched by the failed task.
        Assert.False(await TableExistsAsync("malformed_handler_throw", tables.Delivery.TableName));
        Assert.False(await TableExistsAsync("malformed_handler_throw", tables.Error.TableName));
    }

    [Fact]
    public async Task StaleTransact_CannotCreateLogOrErrorOrUpdateTask()
    {
        DateTimeOffset now = new(2026, 5, 6, 16, 0, 0, TimeSpan.Zero);
        var handler = new RecordingPgPoisonHandler();
        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString, "malformed_stale", new FixedTimeProvider(now), handler);

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();

        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "leased", Content = "healthy", TenantId = TenantId }],
            message => message.PayloadId,
            TenantId,
            Part,
            now.AddMinutes(-1),
            Ct);

        OutboxMessageFilter filter = TestOutboxHost.Filter(Group, "tx-owner", now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];

        Assert.Equal(1, await provider
            .GetRequiredService<IOutboxDeliveryManager>()
            .RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct));

        IOutboxContextOperations<TestMessage> context = buffer[0];
        var failure = new RentFailure(
            OutboxId: context.OutboxId,
            TaskId: context.DeliveryInfo.TaskId,
            PayloadId: context.PayloadId,
            TraceId: context.TraceId,
            PayloadType: TestValue.Required(typeof(TestMessage).FullName),
            ConsumerGroup: Group,
            TenantId: TenantId,
            Part: Part,
            Attempt: context.DeliveryInfo.Attempt,
            Payload: ReadOnlyMemory<byte>.Empty,
            Exception: new InvalidOperationException("stale failure"));

        var failCommand = provider.GetRequiredKeyedService<IFailRentedCommand>(OutboxScope.DefaultKey);

        int updated = await failCommand.ExecuteAsync(
            failure,
            persistError: true,
            filter with { TransactId = "tx-stale" },
            Ct);

        Assert.Equal(0, updated);

        TaskRow task = await ReadMalformedTaskAsync(tables, "leased");
        Assert.Equal(DeliveryStatusCode.Processing, task.Status);
        Assert.Equal(0, task.Attempt);
        Assert.Equal(0, task.DeliveryId);
        Assert.Equal(0, task.ErrorId);

        Assert.Equal(0, await ScalarAsync<long>(
            $"SELECT COUNT(*) FROM {tables.GetQualifiedDeliveryTableName()}"));
        Assert.Equal(0, await ScalarAsync<long>(
            $"SELECT COUNT(*) FROM {tables.GetQualifiedErrorTableName()}"));

        // The real owner still finalizes normally after the stale attempt was rejected.
        int finalized = await failCommand.ExecuteAsync(failure, persistError: true, filter, Ct);
        Assert.Equal(1, finalized);
        Assert.True((await ReadMalformedTaskAsync(tables, "leased")).DeliveryId > 0);
    }

    [Fact]
    public async Task FactoryFailure_PropagatesInsteadOfReturningAnEmptyBufferSlot()
    {
        DateTimeOffset now = new(2026, 5, 6, 17, 0, 0, TimeSpan.Zero);
        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString,
            "malformed_factory",
            new FixedTimeProvider(now),
            contextFactory: new ThrowingContextFactory());

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();

        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "good", Content = "healthy", TenantId = TenantId }],
            message => message.PayloadId,
            TenantId,
            Part,
            now.AddMinutes(-1),
            Ct);

        OutboxMessageFilter filter = TestOutboxHost.Filter(Group, "tx-factory", now);
        var buffer = new IOutboxContextOperations<TestMessage>[1];

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider
                .GetRequiredService<IOutboxDeliveryManager>()
                .RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct));

        Assert.Equal("factory unavailable", exception.Message);
        Assert.Null(buffer[0]);

        TaskRow task = await ReadMalformedTaskAsync(tables, "good");
        Assert.Equal(DeliveryStatusCode.Processing, task.Status);
        Assert.Equal(0, task.Attempt);
        Assert.Equal(0, task.DeliveryId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomSerializer_DataFormatErrorsStillFinalizeOnlyTheMalformedTask(bool binary)
    {
        Exception error = binary ? new InvalidDataException("Invalid bytes") : new FormatException("Invalid text");
        var now = DateTimeOffset.UtcNow;
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString,
            binary ? "malformed_binary" : "malformed_text", new FixedTimeProvider(now),
            serializer: new ThrowingDeserializeSerializer(error));
        await TestOutboxHost.PublishAsync(provider, [new TestMessage { PayloadId = "bad" }],
            m => m.PayloadId, TenantId, Part, now.AddMinutes(-1), Ct);

        var filter = TestOutboxHost.Filter(Group, "bad-format", now);
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        int rented = await manager.RentDelivery<TestMessage>(new IOutboxContextOperations<TestMessage>[1],
            TimeSpan.FromSeconds(30), filter, Ct);

        Assert.Equal(0, rented);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        Assert.Equal(DeliveryStatusCode.MaximumAttemptsError, (await ReadMalformedTaskAsync(tables, "bad")).Status);
    }

    [Fact]
    public async Task SerializerInfrastructureFailures_PropagateWithoutPoisoning()
    {
        DateTimeOffset now = new(2026, 5, 6, 18, 0, 0, TimeSpan.Zero);

        await AssertNotSwallowedAsync(new NotSupportedException("Missing AOT metadata"), customHandler: false);
        await AssertNotSwallowedAsync(new InvalidOperationException("Missing serializer configuration"));
        await AssertNotSwallowedAsync(new IOException("Payload stream disconnected"));
        await AssertNotSwallowedAsync(new OperationCanceledException("serializer cancelled"));
        await AssertNotSwallowedAsync(new OutOfMemoryException("serializer fatal"));

        async Task AssertNotSwallowedAsync(Exception serializerFailure, bool customHandler = true)
        {
            string schema = $"malformed_ser_{Guid.NewGuid():N}";
            var handler = new RecordingPgPoisonHandler();
            await using ServiceProvider provider = TestOutboxHost.Build(
                fixture.ConnectionString,
                schema,
                new FixedTimeProvider(now),
                customHandler ? handler : null,
                serializer: new ThrowingDeserializeSerializer(serializerFailure));

            PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();
            string payloadId = $"payload-{schema}";

            await TestOutboxHost.PublishAsync(
                provider,
                [new TestMessage { PayloadId = payloadId, Content = "healthy", TenantId = TenantId }],
                message => message.PayloadId,
                TenantId,
                Part,
                now.AddMinutes(-1),
                Ct);

            OutboxMessageFilter filter = TestOutboxHost.Filter(Group, $"tx-{schema}", now);
            var buffer = new IOutboxContextOperations<TestMessage>[1];

            Exception thrown = await Assert.ThrowsAnyAsync<Exception>(
                () => provider
                    .GetRequiredService<IOutboxDeliveryManager>()
                    .RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct));

            Assert.Same(serializerFailure, thrown);
            Assert.Empty(handler.Messages);

            TaskRow task = await ReadMalformedTaskAsync(tables, payloadId);
            Assert.Equal(DeliveryStatusCode.Processing, task.Status);
            Assert.Equal(0, task.Attempt);
        }
    }

    [Fact]
    public async Task CancelledRent_DoesNotMaterializePoisonTask()
    {
        DateTimeOffset now = new(2026, 5, 6, 18, 30, 0, TimeSpan.Zero);
        var handler = new RecordingPgPoisonHandler();
        await using ServiceProvider provider = TestOutboxHost.Build(
            fixture.ConnectionString, "malformed_cancelled", new FixedTimeProvider(now), handler);

        PgOutboxTableSettings tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(
            provider,
            [new TestMessage { PayloadId = "never", Content = "healthy", TenantId = TenantId }],
            message => message.PayloadId,
            TenantId,
            Part,
            now.AddMinutes(-1),
            Ct);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        var buffer = new IOutboxContextOperations<TestMessage>[1];
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30),
                TestOutboxHost.Filter(Group, "tx-cancel", now), canceled.Token));

        Assert.Equal(canceled.Token, error.CancellationToken);
        Assert.Empty(handler.Messages);
        if (await TableExistsAsync("malformed_cancelled", tables.TaskQueue.TableName))
        {
            Assert.Equal(0, await ScalarAsync<long>(
                $"SELECT COUNT(*) FROM {tables.GetQualifiedTaskTableName()}"));
        }
    }

    [Fact]
    public async Task SharedException_UsesPerTaskDecisionAndOriginalPayload()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedTimeProvider(now);
        var handler = new SelectiveHandler();
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, "per_task", clock, handler);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(provider,
            [new TestMessage { PayloadId = "default" }, new TestMessage { PayloadId = "handled" }],
            m => m.PayloadId, TenantId, Part, now.AddMinutes(-2), Ct);
        byte[] original = """{ "PayloadId": "handled", "Content": "original" }"""u8.ToArray();
        await CorruptPayloadAsync(tables, "handled", original);

        var filter = TestOutboxHost.Filter(Group, "mixed", now.AddMinutes(-1));
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[2];
        Assert.Equal(2, await manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(30), filter, Ct));
        Assert.Equal(now.AddSeconds(30).ToUnixTimeSeconds(), await ScalarAsync<long>(
            $"SELECT min({tables.TaskQueue.Fields.TaskLockExpiresOn}) FROM {tables.GetQualifiedTaskTableName()}"));

        var shared = new InvalidOperationException("shared");
        foreach (var context in buffer)
        {
            context.Payload.Content = "changed";
            context.Fail(shared);
        }
        Assert.Equal(2, await manager.ReturnDelivery<TestMessage>(buffer, filter, Ct));
        Assert.Equal(original, handler.Original);
        Assert.True((await ReadMalformedTaskAsync(tables, "default")).ErrorId > 0);
        Assert.Equal(0, (await ReadMalformedTaskAsync(tables, "handled")).ErrorId);
    }

    private sealed class SelectiveHandler : IPgOutboxPoisonHandler
    {
        public byte[]? Original { get; private set; }

        public ValueTask<PgOutboxPoisonAction> HandleAsync(PgOutboxPoisonMessage message, CancellationToken cancellationToken)
        {
            if (message.PayloadId != "handled") return ValueTask.FromResult(PgOutboxPoisonAction.Default);
            Original = message.Payload.ToArray();
            return ValueTask.FromResult(PgOutboxPoisonAction.Handled);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SlowPoisonHandler_RenewsLeaseAndReturnsOnlyOwnedMessages(bool steal)
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UtcNow);
        var handler = new BlockingHandler();
        await using var provider = TestOutboxHost.Build(fixture.ConnectionString, steal ? "stolen_handler" : "slow_handler", clock, handler);
        var tables = provider.GetRequiredService<PgOutboxTableSettings>();
        await TestOutboxHost.PublishAsync(provider,
            [new TestMessage { PayloadId = "bad" }, new TestMessage { PayloadId = "good" }],
            m => m.PayloadId, TenantId, Part, clock.Now.AddMinutes(-1), Ct);
        await CorruptPayloadAsync(tables, "bad", "}"u8.ToArray());
        var manager = provider.GetRequiredService<IOutboxDeliveryManager>();
        var buffer = new IOutboxContextOperations<TestMessage>[2];
        var rent = manager.RentDelivery<TestMessage>(buffer, TimeSpan.FromSeconds(1),
            TestOutboxHost.Filter(Group, "slow", clock.Now), Ct);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            clock.Now = clock.Now.AddSeconds(5);
            long expected = clock.Now.AddSeconds(1).ToUnixTimeSeconds();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (await ScalarAsync<long>(
                $"SELECT min({tables.TaskQueue.Fields.TaskLockExpiresOn}) FROM {tables.GetQualifiedTaskTableName()}") < expected)
            {
                await Task.Delay(50, timeout.Token);
            }

            if (steal)
            {
                await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                await connection.OpenAsync(Ct);
                await using var command = new NpgsqlCommand($"""
                    UPDATE {tables.GetQualifiedTaskTableName()}
                    SET {tables.TaskQueue.Fields.TaskTransactId}='another-worker'
                    WHERE {tables.TaskQueue.Fields.MsgPayloadId}='good'
                    """, connection);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
            }
        }
        finally
        {
            handler.Release.TrySetResult();
            await rent;
        }
        Assert.Equal(steal ? 0 : 1, await rent);
        if (!steal) Assert.Equal("good", buffer[0].PayloadId);
    }

    private sealed class BlockingHandler : IPgOutboxPoisonHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<PgOutboxPoisonAction> HandleAsync(PgOutboxPoisonMessage message, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return PgOutboxPoisonAction.Handled;
        }
    }

    private async Task CorruptPayloadAsync(PgOutboxTableSettings tables, string payloadId, byte[] payload)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE {tables.GetQualifiedMsgTableName()}
            SET {tables.Message.Fields.MsgPayload}=@payload
            WHERE {tables.Message.Fields.MsgPayloadId}=@payload_id
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("payload", payload));
        command.Parameters.Add(new NpgsqlParameter("payload_id", payloadId));
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
    }

    private async Task<bool> TableExistsAsync(string schema, string tableName)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT to_regclass(@name) IS NOT NULL",
            connection);
        command.Parameters.Add(new NpgsqlParameter("name", $"\"{schema}\".\"{tableName}\""));
        return Assert.IsType<bool>(await command.ExecuteScalarAsync(Ct));
    }

    private async Task<T> ScalarAsync<T>(string sql, params NpgsqlParameter[] parameters)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        object? value = await command.ExecuteScalarAsync(Ct);
        return (T)Convert.ChangeType(TestValue.Required(value), typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<TaskRow> ReadMalformedTaskAsync(PgOutboxTableSettings tables, string payloadId)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT
              {tables.TaskQueue.Fields.TaskId},
              {tables.TaskQueue.Fields.DeliveryStatusCode},
              {tables.TaskQueue.Fields.DeliveryAttempt},
              {tables.TaskQueue.Fields.DeliveryCreatedAt},
              {tables.TaskQueue.Fields.DeliveryId},
              {tables.TaskQueue.Fields.ErrorId}
            FROM {tables.GetQualifiedTaskTableName()}
            WHERE {tables.TaskQueue.Fields.MsgPayloadId}=@payload_id
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("payload_id", payloadId));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        return new TaskRow(
            TaskId: reader.GetInt64(0),
            Status: (DeliveryStatusCode)reader.GetInt32(1),
            Attempt: reader.GetInt32(2),
            DeliveryCreatedAt: reader.GetInt64(3),
            DeliveryId: reader.GetInt64(4),
            ErrorId: reader.GetInt64(5));
    }

    private async Task<DeliveryRow> ReadDeliveryAsync(PgOutboxTableSettings tables, long taskId)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            $"""
            SELECT
              {tables.Delivery.Fields.DeliveryStatusCode},
              {tables.Delivery.Fields.DeliveryCreatedAt},
              {tables.Delivery.Fields.TaskTransactId},
              {tables.Delivery.Fields.ErrorId}
            FROM {tables.GetQualifiedDeliveryTableName()}
            WHERE {tables.Delivery.Fields.TaskId}=@task_id
            ORDER BY {tables.Delivery.Fields.DeliveryId} DESC
            LIMIT 1
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter("task_id", taskId));
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));

        return new DeliveryRow(
            Status: (DeliveryStatusCode)reader.GetInt32(0),
            CreatedAt: reader.GetInt64(1),
            TransactId: reader.GetString(2),
            ErrorId: reader.GetInt64(3));
    }

    private sealed record TaskRow(
        long TaskId,
        DeliveryStatusCode Status,
        int Attempt,
        long DeliveryCreatedAt,
        long DeliveryId,
        long ErrorId);

    private sealed record DeliveryRow(
        DeliveryStatusCode Status,
        long CreatedAt,
        string TransactId,
        long ErrorId);

    private sealed class ThrowingPoisonHandler : IPgOutboxPoisonHandler
    {
        public int Calls { get; private set; }

        public ValueTask<PgOutboxPoisonAction> HandleAsync(
            PgOutboxPoisonMessage message,
            CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("poison handler failed");
        }
    }

    private sealed class ThrowingContextFactory : IOutboxContextFactory
    {
        public IOutboxContextOperations<TMessage> Create<TMessage>(OutboxDeliveryMessage<TMessage> deliveryMessage)
            => throw new InvalidOperationException("factory unavailable");
    }

    private sealed class ThrowingDeserializeSerializer(Exception failure) : Sa.Outbox.Serialization.IOutboxMessageSerializer
    {
        public T? Deserialize<T>(Stream stream) => throw failure;

        public void Serialize<T>(Stream stream, T value)
            => OutboxMessageSerializer.Instance.Serialize(stream, value);
    }
}
