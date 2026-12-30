using Sa.Outbox.PostgreSql.Services;

namespace Sa.Outbox.PostgreSql.Commands;

internal interface IStartDeliveryCommand
{
    Task<int> ExecuteFill<TMessage>(
        Memory<IOutboxContextOperations<TMessage>> writeBuffer,
        TimeSpan lockDuration,
        OutboxMessageFilter filter,
        RentState state,
        CancellationToken cancellationToken);
}

internal sealed class RentState(
    TimeProvider clock,
    System.Runtime.CompilerServices.ConditionalWeakTable<IOutboxContext, byte[]>? originals)
{
    public TaskCursor Cursor { get; init; }
    public bool KeepOriginals => originals is not null;
    public TimeProvider Clock { get; } = clock;
    public List<RentFailure>? Failures { get; private set; }

    public void AddFailure(RentFailure failure) => (Failures ??= []).Add(failure);

    public void Remember(IOutboxContext context, byte[] payload) => originals?.AddOrUpdate(context, payload);
}
