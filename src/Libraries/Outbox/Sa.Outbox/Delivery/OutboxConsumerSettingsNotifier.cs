using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sa.Outbox.Delivery;

/// <summary>
/// Change notifications for consumer-group settings, split out of
/// <see cref="OutboxConsumerManager"/> so the registry owns snapshots and this type owns the
/// observer list. Notifications fire outside the registry lock, and a throwing listener is logged
/// instead of failing the update.
/// </summary>
internal sealed partial class OutboxConsumerSettingsNotifier
{
    private readonly Dictionary<OutboxGroupKey, List<Action<OutboxConsumerSettings>>> _listeners = [];
    private readonly Lock _lock = new();
    private readonly ILogger _logger;

    internal OutboxConsumerSettingsNotifier(ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;
    }

    public IDisposable Subscribe(OutboxGroupKey key, Action<OutboxConsumerSettings> onChanged)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.GroupId);
        ArgumentNullException.ThrowIfNull(onChanged);

        var subscription = new Subscription(this, key, onChanged);

        lock (_lock)
        {
            if (!_listeners.TryGetValue(key, out var list))
            {
                _listeners[key] = list = [];
            }

            list.Add(onChanged);
        }

        return subscription;
    }

    public void Notify(OutboxGroupKey key, OutboxConsumerSettings newSettings)
    {
        Action<OutboxConsumerSettings>[] listeners;

        lock (_lock)
        {
            // Snapshot. The list is mutated by Subscribe/Dispose, and firing outside the lock
            // used to enumerate that live list — InvalidOperationException, or a skipped callback.
            if (!_listeners.TryGetValue(key, out var list) || list.Count == 0)
                return;

            listeners = list.ToArray();
        }

        foreach (var listener in listeners)
        {
            try
            {
                listener(newSettings);
            }
            catch (Exception ex)
            {
                // Debug.WriteLine is compiled out of Release, so a throwing listener used to vanish.
                LogListenerError(_logger, ex, key.ToString());
            }
        }
    }

    public void Remove(OutboxGroupKey key)
    {
        lock (_lock)
        {
            _listeners.Remove(key);
        }
    }

    [LoggerMessage(
        EventId = 2101,
        Level = LogLevel.Error,
        Message = "Listener error for consumer group '{ConsumerGroupId}'")]
    private static partial void LogListenerError(ILogger logger, Exception exception, string consumerGroupId);

    private sealed class Subscription : IDisposable
    {
        private readonly OutboxConsumerSettingsNotifier _owner;
        private readonly OutboxGroupKey _key;
        private readonly Action<OutboxConsumerSettings> _callback;
        private bool _disposed;

        internal Subscription(
            OutboxConsumerSettingsNotifier owner,
            OutboxGroupKey key,
            Action<OutboxConsumerSettings> callback)
        {
            _owner = owner;
            _key = key;
            _callback = callback;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            lock (_owner._lock)
            {
                if (_owner._listeners.TryGetValue(_key, out var list))
                {
                    list.Remove(_callback);
                }
            }
        }
    }
}
