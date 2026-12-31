using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media;

internal static class MediaRegistration
{
    internal static IServiceCollection Register<T>(IServiceCollection services, string? key, Action register)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(T) && Equals(d.ServiceKey, key)))
            throw new InvalidOperationException($"{typeof(T).Name} already registered for '{key}'.");
        int start = services.Count;
        try
        {
            register();
            return services;
        }
        catch
        {
            while (services.Count > start) services.RemoveAt(services.Count - 1);
            throw;
        }
    }

    internal static T Settings<T>(IServiceProvider provider, string? key) where T : class, new()
        => key is null ? provider.GetRequiredService<IOptions<T>>().Value
            : provider.GetRequiredService<IOptionsMonitor<T>>().Get(key);
}
