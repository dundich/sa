using Sa.Outbox.PostgreSql.Commands;

namespace Sa.Outbox.PostgreSqlTests.Commands;

public sealed class PgMessageIdentityTests
{
    [Theory]
    [InlineData(1L)]
    [InlineData(4294967297L)]
    [InlineData(long.MaxValue)]
    public void IdentityIsStableAndPreservesTheFullSequence(long sequence)
    {
        var scope = new PgMessageIdentity("primary", "public.messages");
        var id = scope.ToOutboxId(sequence);
        Assert.Equal(sequence, PgMessageIdentity.Sequence(id));
        Assert.Equal(id, new PgMessageIdentity("primary", "public.messages").ToOutboxId(sequence));
        Assert.NotEqual(id, scope.ToOutboxId(sequence - 1));
        Assert.NotEqual(id, new PgMessageIdentity("secondary", "public.messages").ToOutboxId(sequence));
        Assert.NotEqual(id, new PgMessageIdentity("primary", "other.messages").ToOutboxId(sequence));
    }
}
