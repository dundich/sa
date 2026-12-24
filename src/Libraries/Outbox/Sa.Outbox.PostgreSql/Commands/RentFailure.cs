namespace Sa.Outbox.PostgreSql.Commands;

/// <summary>A rented task whose payload could not be materialized for the consumer.</summary>
internal sealed record RentFailure(
    Guid OutboxId,
    long TaskId,
    string PayloadId,
    Guid TraceId,
    string PayloadType,
    string ConsumerGroup,
    int TenantId,
    string Part,
    int Attempt,
    ReadOnlyMemory<byte> Payload,
    Exception Exception,
    bool Expired = false);

internal interface IFailRentedCommand
{
    Task<int> ExecuteAsync(
        RentFailure failure,
        bool persistError,
        OutboxMessageFilter filter,
        CancellationToken cancellationToken);
}
