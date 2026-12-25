using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Delivery;

public sealed partial class ConsumerHandlerBuilder<TInput>
{
    private static IDeliveryContext RequireContext(IDeliveryContext? context)
        => context ?? throw new InvalidOperationException("Missing delivery context.");

    /// <summary>Handle a single message with its borrowed delivery context without creating a DI scope.</summary>
    public IDeliveryBuilder RunWithContext(Func<TInput, IDeliveryContext, CancellationToken, ValueTask> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(true, (_, input, context, ct) => handler(input, RequireContext(context), ct));
    }

    /// <summary>Handle one message with a borrowed context and services from a fresh DI scope.</summary>
    public IDeliveryBuilder RunWithContext<T1>(Func<TInput, IDeliveryContext, T1, CancellationToken, ValueTask> handler)
        where T1 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(true, (sp, input, context, ct) => handler(input, RequireContext(context),
            sp.GetRequiredService<T1>(),
            ct), typeof(T1));
    }

    /// <summary>Handle one message with a borrowed context and services from a fresh DI scope.</summary>
    public IDeliveryBuilder RunWithContext<T1, T2>(Func<TInput, IDeliveryContext, T1, T2, CancellationToken, ValueTask> handler)
        where T1 : notnull
        where T2 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(true, (sp, input, context, ct) => handler(input, RequireContext(context),
            sp.GetRequiredService<T1>(),
            sp.GetRequiredService<T2>(),
            ct), typeof(T1), typeof(T2));
    }

    /// <summary>Handle one message with a borrowed context and services from a fresh DI scope.</summary>
    public IDeliveryBuilder RunWithContext<T1, T2, T3>(Func<TInput, IDeliveryContext, T1, T2, T3, CancellationToken, ValueTask> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(true, (sp, input, context, ct) => handler(input, RequireContext(context),
            sp.GetRequiredService<T1>(),
            sp.GetRequiredService<T2>(),
            sp.GetRequiredService<T3>(),
            ct), typeof(T1), typeof(T2), typeof(T3));
    }

    /// <summary>Handle one message with a borrowed context and services from a fresh DI scope.</summary>
    public IDeliveryBuilder RunWithContext<T1, T2, T3, T4>(Func<TInput, IDeliveryContext, T1, T2, T3, T4, CancellationToken, ValueTask> handler)
        where T1 : notnull
        where T2 : notnull
        where T3 : notnull
        where T4 : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Complete(true, (sp, input, context, ct) => handler(input, RequireContext(context),
            sp.GetRequiredService<T1>(),
            sp.GetRequiredService<T2>(),
            sp.GetRequiredService<T3>(),
            sp.GetRequiredService<T4>(),
            ct), typeof(T1), typeof(T2), typeof(T3), typeof(T4));
    }
}
