using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Delivery;

internal sealed class ConsumerHandler<TInput>(
    Func<IServiceProvider, TInput, IDeliveryContext?, CancellationToken, ValueTask> invoke, bool scoped, bool withContext)
{
    internal bool WithContext { get; } = withContext;

    internal ValueTask Invoke(IServiceProvider provider, TInput input, IDeliveryContext? context, CancellationToken cancellationToken)
        => scoped ? InvokeScoped(provider, input, context, cancellationToken)
            : invoke(provider, input, context, cancellationToken);

    private async ValueTask InvokeScoped(IServiceProvider provider, TInput input, IDeliveryContext? context, CancellationToken cancellationToken)
    {
        await using var scope = provider.CreateAsyncScope();
        await invoke(scope.ServiceProvider, input, context, cancellationToken).ConfigureAwait(false);
    }
}
