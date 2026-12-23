using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Delivery;

/// <summary>Configures a payload or batch handler. Call Run or RunWithContext exactly once to register it.</summary>
/// <remarks>Delegates may run concurrently. Resolve scoped services via handler parameters
/// instead of capturing them. Each call with service parameters gets its own async scope.</remarks>
public sealed partial class ConsumerHandlerBuilder<TInput>
{
    private readonly Func<ConsumerHandler<TInput>, Action<IServiceProvider, OutboxConsumerSettingsBuilder>?, IDeliveryBuilder> _register;
    private Action<IServiceProvider, OutboxConsumerSettingsBuilder>? _configure;
    private bool _completed;

    internal ConsumerHandlerBuilder(
        Func<ConsumerHandler<TInput>, Action<IServiceProvider, OutboxConsumerSettingsBuilder>?, IDeliveryBuilder> register)
        => _register = register;

    /// <summary>Apply additional delivery settings after provider defaults, in registration order.</summary>
    public ConsumerHandlerBuilder<TInput> Configure(Action<IServiceProvider, OutboxConsumerSettingsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        EnsureOpen();
        _configure += configure;
        return this;
    }

    /// <summary>Limit how many messages storage may return per fetch.</summary>
    public ConsumerHandlerBuilder<TInput> WithMaxBatchSize(int maxBatchSize)
        => Configure((_, settings) => settings.WithMaxBatchSize(maxBatchSize));

    /// <summary>Limit delivery attempts before marking a retryable failure permanent.</summary>
    public ConsumerHandlerBuilder<TInput> WithMaxDeliveryAttempts(int maxDeliveryAttempts)
        => Configure((_, settings) => settings.WithMaxDeliveryAttempts(maxDeliveryAttempts));

    /// <summary>Set the interval between delivery runs.</summary>
    public ConsumerHandlerBuilder<TInput> WithInterval(TimeSpan interval)
        => Configure((_, settings) => settings.WithInterval(interval));

    /// <summary>Start the first run without an initial delay.</summary>
    public ConsumerHandlerBuilder<TInput> StartImmediately()
        => Configure(static (_, settings) => settings.StartImmediately());

    private void EnsureOpen()
    {
        if (_completed)
            throw new InvalidOperationException("A handler already completed this consumer registration.");
    }

    private IDeliveryBuilder Complete(bool withContext,
        Func<IServiceProvider, TInput, IDeliveryContext?, CancellationToken, ValueTask> invoke, params Type[] dependencies)
    {
        EnsureOpen();
        bool scoped = dependencies.Length != 0;
        var configure = _configure;
        var result = _register(new ConsumerHandler<TInput>(invoke, scoped, withContext), scoped ? ValidateAndConfigure : configure);
        _completed = true;
        return result;

        void ValidateAndConfigure(IServiceProvider sp, OutboxConsumerSettingsBuilder settings)
        {
            // Validate registrations without constructing a scoped dependency at the root.
            if (sp.GetService<IServiceProviderIsService>() is { } registry)
            {
                foreach (var type in dependencies)
                {
                    if (!registry.IsService(type))
                        throw new InvalidOperationException($"Missing service '{type}' for Outbox handler '{typeof(TInput)}'.");
                }
            }

            configure?.Invoke(sp, settings);
        }
    }

    /// <summary>Register a handler without creating a DI scope.</summary>
    public IDeliveryBuilder Run(Func<TInput, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(false, (_, input, _, ct) => handler(input, ct));
    }

    /// <summary>Register a handler with dependencies resolved from a fresh DI scope.</summary>
    public IDeliveryBuilder Run<T1>(Func<TInput, T1, CancellationToken, ValueTask> handler)
        where T1 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(false, (sp, input, _, ct) => handler(input,
            sp.GetRequiredService<T1>(),
            ct), typeof(T1));
    }

    /// <summary>Register a handler with dependencies resolved from a fresh DI scope.</summary>
    public IDeliveryBuilder Run<T1, T2>(Func<TInput, T1, T2, CancellationToken, ValueTask> handler)
        where T1 : notnull
        where T2 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(false, (sp, input, _, ct) => handler(input,
            sp.GetRequiredService<T1>(),
            sp.GetRequiredService<T2>(),
            ct), typeof(T1), typeof(T2));
    }

    /// <summary>Register a handler with dependencies resolved from a fresh DI scope.</summary>
    public IDeliveryBuilder Run<T1, T2, T3>(Func<TInput, T1, T2, T3, CancellationToken, ValueTask> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(false, (sp, input, _, ct) => handler(input,
            sp.GetRequiredService<T1>(),
            sp.GetRequiredService<T2>(),
            sp.GetRequiredService<T3>(),
            ct), typeof(T1), typeof(T2), typeof(T3));
    }

    /// <summary>Register a handler with dependencies resolved from a fresh DI scope.</summary>
    public IDeliveryBuilder Run<T1, T2, T3, T4>(Func<TInput, T1, T2, T3, T4, CancellationToken, ValueTask> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
        where T4 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(false, (sp, input, _, ct) => handler(input,
            sp.GetRequiredService<T1>(),
            sp.GetRequiredService<T2>(),
            sp.GetRequiredService<T3>(),
            sp.GetRequiredService<T4>(),
            ct), typeof(T1), typeof(T2), typeof(T3), typeof(T4));
    }
}
