using Microsoft.Extensions.DependencyInjection;

namespace Sa.Outbox.Delivery;

internal sealed class ConsumerHandler<TInput>(
    Func<IServiceProvider, TInput, CancellationToken, ValueTask> invoke, bool scoped)
{
    internal ValueTask Invoke(IServiceProvider provider, TInput input, CancellationToken cancellationToken)
        => scoped ? InvokeScoped(provider, input, cancellationToken) : invoke(provider, input, cancellationToken);

    private async ValueTask InvokeScoped(IServiceProvider provider, TInput input, CancellationToken cancellationToken)
    {
        await using var scope = provider.CreateAsyncScope();
        await invoke(scope.ServiceProvider, input, cancellationToken).ConfigureAwait(false);
    }
}
