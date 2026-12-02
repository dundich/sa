namespace Sa.Outbox.Delivery;

/// <summary>
/// Fluent builder for creating <see cref="OutboxConsumerSettings"/> at bootstrap. Runtime updates
/// go through <see cref="IOutboxConsumerManager.Apply(OutboxGroupKey, Func{OutboxConsumerSettings, OutboxConsumerSettings})"/>,
/// which takes a transform over the current immutable snapshot.
/// </summary>
public sealed class OutboxConsumerSettingsBuilder
{
    private string? _consumerGroupId;
    private bool? _asSingleton;
    private TimeSpan? _interval;
    private TimeSpan? _initialDelay;
    private int? _concurrencyLimit;
    private int? _maxConcurrency;
    private int? _retryCountOnError;
    private int? _maxBatchSize;
    private int? _maxProcessingIterations;
    private TimeSpan? _iterationDelay;
    private TimeSpan? _lockDuration;
    private TimeSpan? _lockRenewal;
    private TimeSpan? _lookbackInterval;
    private int? _maxDeliveryAttempts;
    private TimeSpan? _batchingWindow;
    private TimeSpan? _perTenantTimeout;
    private int? _perTenantMaxDegreeOfParallelism;
    private bool? _paused;
    private TimeSpan? _idleMaxInterval;
    private string? _providerKey;
    private object? _tag;

    // ── Bootstrap: build from scratch ─────────────────────────

    /// <summary>
    /// Builds a new <see cref="OutboxConsumerSettings"/> from the configured values.
    /// All unspecified fields receive sensible defaults.
    /// </summary>
    public OutboxConsumerSettings Build()
    {
        return new OutboxConsumerSettings
        {
            ConsumerGroupId = _consumerGroupId ?? throw new InvalidOperationException("ConsumerGroupId is required."),
            AsSingleton = _asSingleton ?? OutboxDefaults.AsSingleton,
            Interval = _interval ?? OutboxDefaults.Interval,
            InitialDelay = _initialDelay ?? OutboxDefaults.InitialDelay,
            ConcurrencyLimit = _concurrencyLimit ?? OutboxDefaults.ConcurrencyLimit,
            MaxConcurrency = _maxConcurrency ?? OutboxDefaults.MaxConcurrency,
            RetryCountOnError = _retryCountOnError ?? OutboxDefaults.RetryCountOnError,
            MaxBatchSize = _maxBatchSize ?? OutboxDefaults.MaxBatchSize,
            MaxProcessingIterations = _maxProcessingIterations ?? OutboxDefaults.MaxProcessingIterations,
            IterationDelay = _iterationDelay ?? OutboxDefaults.IterationDelay,
            LockDuration = _lockDuration ?? OutboxDefaults.LockDuration,
            LockRenewal = _lockRenewal ?? OutboxDefaults.LockRenewal,
            LookbackInterval = _lookbackInterval ?? OutboxDefaults.LookbackInterval,
            MaxDeliveryAttempts = _maxDeliveryAttempts ?? OutboxDefaults.MaxDeliveryAttempts,
            BatchingWindow = _batchingWindow ?? OutboxDefaults.BatchingWindow,
            PerTenantTimeout = _perTenantTimeout ?? OutboxDefaults.PerTenantTimeout,
            PerTenantMaxDegreeOfParallelism = _perTenantMaxDegreeOfParallelism ?? OutboxDefaults.PerTenantMaxDegreeOfParallelism,
            Paused = _paused ?? OutboxDefaults.Paused,
            Version = 0,
            ProviderKey = _providerKey ?? OutboxScope.DefaultKey,
            IdleMaxInterval = _idleMaxInterval ?? OutboxDefaults.IdleMaxInterval,
            Tag = _tag
        };
    }


    // ── Fluent setters ────────────────────────────────────────

    /// <summary>
    /// Sets the consumer group identifier. Required for <see cref="Build"/>.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithConsumerGroupId(string consumerGroupId)
    {
        _consumerGroupId = consumerGroupId ?? throw new ArgumentNullException(nameof(consumerGroupId));
        return this;
    }

    /// <summary>
    /// Sets the provider key of the storage this group belongs to (the outbox scope key).
    /// Pinned by the registration, like the group id: the key selects the keyed storage contracts
    /// at delivery time.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithProviderKey(string providerKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        _providerKey = providerKey;
        return this;
    }

    /// <summary>
    /// Sets singleton lifetime for the associated consumer.
    /// </summary>
    public OutboxConsumerSettingsBuilder AsSingleton(bool value = true)
    {
        _asSingleton = value;
        return this;
    }

    // Schedule

    /// <summary>
    /// Sets the interval between job executions.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithInterval(TimeSpan interval)
    {
        _interval = interval;
        return this;
    }

    /// <summary>
    /// Sets the initial delay before the first execution.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithInitialDelay(TimeSpan initialDelay)
    {
        _initialDelay = initialDelay;
        return this;
    }

    /// <summary>
    /// Starts immediately (zero initial delay).
    /// </summary>
    public OutboxConsumerSettingsBuilder StartImmediately()
    {
        _initialDelay = TimeSpan.Zero;
        return this;
    }

    /// <summary>
    /// Sets the starting concurrency limit.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithConcurrencyLimit(int concurrencyLimit)
    {
        ThrowIf(OutboxConsumerSettingsValidation.NonNegative(nameof(OutboxConsumerSettings.ConcurrencyLimit), concurrencyLimit), nameof(concurrencyLimit));
        _concurrencyLimit = concurrencyLimit;
        return this;
    }

    /// <summary>
    /// Sets the maximum concurrency allowed.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithMaxConcurrency(int maxConcurrency)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.MaxConcurrency), maxConcurrency), nameof(maxConcurrency));
        _maxConcurrency = maxConcurrency;
        return this;
    }

    /// <summary>
    /// Sets the number of retry attempts on error.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithRetryCountOnError(int retryCountOnError)
    {
        ThrowIf(OutboxConsumerSettingsValidation.NonNegative(nameof(OutboxConsumerSettings.RetryCountOnError), retryCountOnError), nameof(retryCountOnError));
        _retryCountOnError = retryCountOnError;
        return this;
    }

    /// <summary>
    /// Configures no retries on error.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithNoRetries() => WithRetryCountOnError(0);

    /// <summary>
    /// Configures infinite retries on error.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithInfiniteRetries() => WithRetryCountOnError(int.MaxValue);

    // Consumption

    /// <summary>
    /// Sets the maximum batch size for database polling.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithMaxBatchSize(int maxBatchSize)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.MaxBatchSize), maxBatchSize), nameof(maxBatchSize));
        _maxBatchSize = maxBatchSize;
        return this;
    }

    /// <summary>
    /// Sets the maximum processing iterations. -1 means unlimited (greedy mode).
    /// </summary>
    public OutboxConsumerSettingsBuilder WithMaxProcessingIterations(int maxProcessingIterations)
    {
        ThrowIf(OutboxConsumerSettingsValidation.AtLeastMinusOne(nameof(OutboxConsumerSettings.MaxProcessingIterations), maxProcessingIterations), nameof(maxProcessingIterations));
        _maxProcessingIterations = maxProcessingIterations;
        return this;
    }

    /// <summary>
    /// Configures single-iteration processing.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithSingleIteration() => WithMaxProcessingIterations(1);

    /// <summary>
    /// Configures unlimited iterations (greedy mode).
    /// </summary>
    public OutboxConsumerSettingsBuilder WithUnlimitedIterations() => WithMaxProcessingIterations(-1);

    /// <summary>
    /// Sets the delay between processing iterations.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithIterationDelay(TimeSpan iterationDelay)
    {
        ThrowIf(OutboxConsumerSettingsValidation.NonNegative(nameof(OutboxConsumerSettings.IterationDelay), iterationDelay), nameof(iterationDelay));
        _iterationDelay = iterationDelay;
        return this;
    }

    // Idle / empty-queue back-off

    /// <summary>
    /// Enables adaptive back-off of the poll period while the queue stays empty. The wait grows
    /// from <see cref="WithInterval(TimeSpan)"/> towards <paramref name="maxInterval"/> according
    /// to the registered <see cref="IEmptyQueueWaitStrategy"/>. Must be >= the configured interval.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithIdleBackoff(TimeSpan maxInterval)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.IdleMaxInterval), maxInterval), nameof(maxInterval));
        _idleMaxInterval = maxInterval;
        return this;
    }

    /// <summary>
    /// Disables adaptive back-off: the poll period always stays at
    /// <see cref="WithInterval(TimeSpan)"/>. This is the default.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithFixedInterval()
    {
        _idleMaxInterval = TimeSpan.Zero;
        return this;
    }

    /// <summary>
    /// Sets the message lock duration. Must be greater than TimeSpan.Zero.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithLockDuration(TimeSpan lockDuration)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.LockDuration), lockDuration), nameof(lockDuration));
        _lockDuration = lockDuration;
        return this;
    }

    /// <summary>
    /// Effectively disables the lock: sets a minimal <see cref="NoLockDuration"/> TTL, so a task
    /// becomes re-rentable almost immediately. Useful when a batch is delivered at-least-once and
    /// a long lock is not worth the latency. <see cref="WithLockRenewal(TimeSpan)"/> must still be
    /// less than this value.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithNoLockDuration() => WithLockDuration(NoLockDuration);

    /// <summary>
    /// The TTL applied by <see cref="WithNoLockDuration"/>.
    /// </summary>
    public static readonly TimeSpan NoLockDuration = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Sets the lock renewal time. Must be greater than TimeSpan.Zero and less than
    /// <see cref="WithLockDuration(TimeSpan)"/> value.
    /// Cross-field validation runs in <see cref="OutboxConsumerSettings.ThrowIfInvalid"/> when the
    /// built settings are registered or applied; <see cref="Build"/> itself only fills in defaults.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithLockRenewal(TimeSpan lockRenewal)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.LockRenewal), lockRenewal), nameof(lockRenewal));
        _lockRenewal = lockRenewal;
        return this;
    }

    /// <summary>
    /// Sets the lookback interval for selecting messages.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithLookbackInterval(TimeSpan lookbackInterval)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.LookbackInterval), lookbackInterval), nameof(lookbackInterval));
        _lookbackInterval = lookbackInterval;
        return this;
    }

    /// <summary>
    /// Sets the maximum delivery attempts.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithMaxDeliveryAttempts(int maxDeliveryAttempts)
    {
        ThrowIf(OutboxConsumerSettingsValidation.Positive(nameof(OutboxConsumerSettings.MaxDeliveryAttempts), maxDeliveryAttempts), nameof(maxDeliveryAttempts));
        _maxDeliveryAttempts = maxDeliveryAttempts;
        return this;
    }

    /// <summary>
    /// Sets the batching window for accumulating messages.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithBatchingWindow(TimeSpan batchingWindow)
    {
        ThrowIf(OutboxConsumerSettingsValidation.NonNegative(nameof(OutboxConsumerSettings.BatchingWindow), batchingWindow), nameof(batchingWindow));
        _batchingWindow = batchingWindow;
        return this;
    }

    /// <summary>
    /// Disables batching window — take whatever is available now.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithNoBatchingWindow() => WithBatchingWindow(TimeSpan.Zero);

    /// <summary>
    /// Sets the per-tenant processing timeout.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithPerTenantTimeout(TimeSpan perTenantTimeout)
    {
        ThrowIf(OutboxConsumerSettingsValidation.NonNegative(nameof(OutboxConsumerSettings.PerTenantTimeout), perTenantTimeout), nameof(perTenantTimeout));
        _perTenantTimeout = perTenantTimeout;
        return this;
    }

    /// <summary>
    /// Sets the maximum degree of tenant parallelism.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithPerTenantMaxDegreeOfParallelism(int degree)
    {
        ThrowIfRange(OutboxConsumerSettingsValidation.ParallelDegree(degree), nameof(degree), degree);
        _perTenantMaxDegreeOfParallelism = degree;
        return this;
    }

    /// <summary>
    /// Configures sequential processing (no parallelism).
    /// </summary>
    public OutboxConsumerSettingsBuilder WithTenantSequentialProcessing() => WithPerTenantMaxDegreeOfParallelism(1);

    /// <summary>
    /// Configures parallel processing using all available processors.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithTenantMaxParallelism() => WithPerTenantMaxDegreeOfParallelism(-1);

    // Lifecycle

    /// <summary>
    /// Marks the consumer group as paused.
    /// </summary>
    public OutboxConsumerSettingsBuilder Paused(bool paused = true)
    {
        _paused = paused;
        return this;
    }

    /// <summary>
    /// Convenience overload to explicitly set resumed state.
    /// </summary>
    public OutboxConsumerSettingsBuilder Resumed() => Paused(false);


    /// <summary>
    /// Sets user custom tag.
    /// </summary>
    public OutboxConsumerSettingsBuilder WithTag(object tag)
    {
        _tag = tag;
        return this;
    }

    private static void ThrowIf(string? error, string paramName)
    {
        if (error is not null) throw new ArgumentException(error, paramName);
    }

    private static void ThrowIfRange(string? error, string paramName, int actualValue)
    {
        if (error is not null) throw new ArgumentOutOfRangeException(paramName, actualValue, error);
    }
}
