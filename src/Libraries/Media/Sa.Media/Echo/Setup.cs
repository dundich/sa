using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo.Configuration;
using Sa.Media.Echo.Core;

namespace Sa.Media.Echo;

/// <summary>Dependency injection for Echo.</summary>
public static class Setup
{
    /// <summary>Register a singleton IEchoSeparator with default options.</summary>
    public static IServiceCollection AddSaEcho(this IServiceCollection services,
        Action<EchoOptions>? configure = null, string? sectionPath = null)
        => Register(services, null, configure, sectionPath);

    /// <summary>Register an independent singleton whose key is also its options name.</summary>
    public static IServiceCollection AddKeyedSaEcho(this IServiceCollection services, string key,
        Action<EchoOptions>? configure = null, string? sectionPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure, sectionPath);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key,
        Action<EchoOptions>? configure, string? sectionPath)
        => MediaRegistration.Register<IEchoSeparator>(services, key, () =>
        {
            EchoConfigurator.RegisterOptions(services, key, configure, sectionPath);

            services.AddKeyedSingleton<IEchoSeparator>(key, (sp, _) => new EchoSeparator(MediaRegistration.Settings<EchoOptions>(sp, key)));
        });
}
