namespace Sa.Outbox.PostgreSql;

/// <summary>One committed loss aggregate. PeriodEnd is exclusive.</summary>
public sealed record OutboxLoss
{
    /// <summary>Original tenant.</summary>
    public required int TenantId { get; init; }
    /// <summary>Delivery subscription.</summary>
    public required string ConsumerGroup { get; init; }
    /// <summary>Message branch.</summary>
    public required string Part { get; init; }
    /// <summary>Message type registry key.</summary>
    public required long MessageTypeId { get; init; }
    /// <summary>First instant of the retired source leaf.</summary>
    public required DateTimeOffset PeriodStart { get; init; }
    /// <summary>Exclusive end of the retired source leaf.</summary>
    public required DateTimeOffset PeriodEnd { get; init; }
    /// <summary>Message or TaskQueue.</summary>
    public required string Source { get; init; }
    /// <summary>Loss classification.</summary>
    public required string Reason { get; init; }
    /// <summary>Number of affected deliveries in this bucket.</summary>
    public required long LostCount { get; init; }
    /// <summary>UTC detection time, also the log partition key.</summary>
    public required DateTimeOffset DetectedAt { get; init; }
}

/// <summary>Optional exact matches and half-open detection window.</summary>
public sealed record OutboxLossQuery(int? TenantId = null, string? ConsumerGroup = null, string? Part = null,
    long? MessageTypeId = null, string? Source = null, string? Reason = null,
    DateTimeOffset? From = null, DateTimeOffset? Until = null);

/// <summary>Read committed summaries from one provider.</summary>
public interface IOutboxLossReader
{
    /// <summary>Stream matching rows in detection order.</summary>
    IAsyncEnumerable<OutboxLoss> EnumerateAsync(OutboxLossQuery? query = null, CancellationToken cancellationToken = default);
}
