namespace Sa.Outbox.Publication;

/// <summary>Groups in first-seen order and evaluates the tenant selector once per message.</summary>
internal sealed class TenantBatches<TMessage>
{
    private readonly Dictionary<int, List<TMessage>> _byTenant = [];
    private readonly List<(int TenantId, List<TMessage> Messages)> _ordered = [];

    // A null result means the caller can send its original array or list directly.
    // Other collections may be single-pass, so always buffer them during enumeration.
    internal static List<(int TenantId, List<TMessage> Messages)>? Split(
        IReadOnlyCollection<TMessage> messages,
        Func<TMessage, int> select,
        CancellationToken cancellationToken,
        out int tenantId)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(select);
        cancellationToken.ThrowIfCancellationRequested();
        tenantId = default;
        if (messages is TMessage[] array && array.Length > 0)
        {
            tenantId = select(array[0]);
            for (int i = 1; i < array.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int next = select(array[i]);
                if (next != tenantId)
                    return SplitMixed(array, select, tenantId, next, i, cancellationToken);
            }
            return null;
        }
        if (messages is List<TMessage> list && list.Count > 0)
        {
            tenantId = select(list[0]);
            for (int i = 1; i < list.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int next = select(list[i]);
                if (next != tenantId)
                    return SplitMixed(list, select, tenantId, next, i, cancellationToken);
            }
            return null;
        }

        var groups = new TenantBatches<TMessage>();
        foreach (var message in messages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            groups.Add(select(message), message);
        }
        return groups._ordered;
    }

    private static List<(int TenantId, List<TMessage> Messages)> SplitMixed(
        IReadOnlyList<TMessage> messages, Func<TMessage, int> select,
        int first, int next, int split, CancellationToken cancellationToken)
    {
        var groups = new TenantBatches<TMessage>();
        var prefix = groups.Create(first, split);
        for (int i = 0; i < split; i++) prefix.Add(messages[i]);
        groups.Add(next, messages[split]);
        for (int i = split + 1; i < messages.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            groups.Add(select(messages[i]), messages[i]);
        }
        return groups._ordered;
    }

    private void Add(int tenantId, TMessage item)
    {
        if (!_byTenant.TryGetValue(tenantId, out var group))
            group = Create(tenantId, 1);
        group.Add(item);
    }

    private List<TMessage> Create(int tenantId, int capacity)
    {
        List<TMessage> group = new(capacity);
        _byTenant.Add(tenantId, group);
        _ordered.Add((tenantId, group));
        return group;
    }
}
