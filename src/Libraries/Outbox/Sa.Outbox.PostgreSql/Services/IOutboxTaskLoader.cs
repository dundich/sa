namespace Sa.Outbox.PostgreSql.Services;


// Publish the bound and its exceptions together. Never mutate the array after publication:
// a concurrent rental may still be binding the previous snapshot to an Npgsql command.
internal readonly record struct TaskCursor(long Floor, long[]? RetryIds = null);

/// <summary>Outcome of one task-queue load for a consumer group.</summary>
internal readonly record struct LoadGroupResult
{
    internal TaskCursor Cursor { get; init; }
    internal ConsumerGroupLockKeys.Entry? Entry { get; init; }
    internal bool KnownEmpty { get; init; }

    /// <summary>Rows copied into the queue by the load.</summary>
    public int CopiedRows { get; init; }

    /// <summary>The message sequence number the next load starts from.</summary>
    public long NewOffset { get; init; }

    /// <summary>The result of a load that found nothing.</summary>
    public static LoadGroupResult Empty => default;

    /// <summary>Whether the load copied no rows.</summary>
    /// <returns><see langword="true"/> when nothing was loaded.</returns>
    public bool IsEmpty() => CopiedRows <= 0 || NewOffset == 0;
}


internal interface IOutboxTaskLoader
{
    /// <summary>
    /// Подгружаеи новые задания для консьюмера из таблицы вх. сообщений _msg$
    /// </summary>
    Task<LoadGroupResult> LoadNewTasksAsync(
        OutboxMessageFilter filter, int batchSize, CancellationToken cancellationToken = default);
}
