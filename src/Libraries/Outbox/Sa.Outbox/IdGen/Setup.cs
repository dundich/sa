using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sa.Outbox.IdGen;

internal static class Setup
{
    /// <summary>
    /// Registers the default generator once. <c>TryAdd</c> keeps a generator the application
    /// registered earlier: replacing it here would silently change ids the application already
    /// relies on.
    /// </summary>
    public static IServiceCollection AddOutboxIdGen(this IServiceCollection services)
    {
        services.TryAddSingleton<IOutboxIdGenerator, OutboxIdGenerator>();

        return services;
    }
}
