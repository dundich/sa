using Microsoft.Extensions.DependencyInjection;
using Sa.Outbox;
using Sa.Outbox.PostgreSql;
using Sa.Outbox.Serialization;

namespace Sa.Outbox.PostgreSqlTests.Serialization;

public class PgOutboxSerializerCompositionTests
{
    private sealed class Codec : IOutboxMessageSerializer, IDisposable, IAsyncDisposable
    {
        public int Disposals { get; private set; }

        public T? Deserialize<T>(Stream stream) => JsonOutboxMessageSerializer.Instance.Deserialize<T>(stream);

        public void Serialize<T>(Stream stream, T value) => JsonOutboxMessageSerializer.Instance.Serialize(stream, value);

        public void Dispose() => Disposals++;

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Factory_CreatesAndDisposesOneSerializer(bool disposeAsync)
    {
        int calls = 0;
        var provider = new ServiceCollection()
            .AddSaOutboxUsingPostgreSql(pg => pg.WithMessageSerializer(_ =>
            {
                calls++;
                return new Codec();
            }))
            .BuildServiceProvider();

        var codec = Assert.IsType<Codec>(provider.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey));
        Assert.Same(codec, provider.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey));
        Assert.Same(JsonOutboxMessageSerializer.Instance, provider.GetRequiredService<IOutboxMessageSerializer>());
        Assert.Equal(1, calls);
        if (disposeAsync) await provider.DisposeAsync();
        else provider.Dispose();
        Assert.Equal(1, codec.Disposals);
    }

    [Fact]
    public async Task SharedSerializer_BorrowedByTwoProviders_IsDisposedOnlyByCore()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxMessageSerializer, Codec>();
        services.AddSaOutboxUsingPostgreSql();
        services.AddSaOutboxUsingPostgreSql(scopeKey: "other");
        var provider = services.BuildServiceProvider();
        var codec = Assert.IsType<Codec>(provider.GetRequiredService<IOutboxMessageSerializer>());
        foreach (var key in new[] { OutboxScope.DefaultKey, "other" })
        {
            var serializer = provider.GetRequiredKeyedService<IOutboxMessageSerializer>(key);
            using var stream = new MemoryStream();
            serializer.Serialize(stream, 42);
            stream.Position = 0;
            Assert.Equal(42, serializer.Deserialize<int>(stream));
        }

        await provider.DisposeAsync();
        Assert.Equal(1, codec.Disposals);
    }

    [Fact]
    public void TypeIsOwnedByProvider_ExplicitInstanceIsOwnedByCaller()
    {
        using var supplied = new Codec();
        var provider = new ServiceCollection()
            .AddSaOutboxUsingPostgreSql(pg => pg.WithMessageSerializer<Codec>())
            .AddSaOutboxUsingPostgreSql("other", pg => pg.WithMessageSerializer(supplied))
            .BuildServiceProvider();
        var created = Assert.IsType<Codec>(provider.GetRequiredKeyedService<IOutboxMessageSerializer>(OutboxScope.DefaultKey));
        Assert.Same(supplied, provider.GetRequiredKeyedService<IOutboxMessageSerializer>("other"));
        provider.Dispose();
        Assert.Equal(1, created.Disposals);
        Assert.Equal(0, supplied.Disposals);
    }
}
