using Microsoft.Extensions.Configuration.Binder.SourceGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media.Echo;

/// <summary>Dependency injection for Echo.</summary>
public static class Setup
{
    /// <summary>Register a singleton EchoSeparator with default options.</summary>
    public static IServiceCollection AddSaEcho(this IServiceCollection services, Action<EchoBuilder>? configure = null)
        => Register(services, null, configure);

    /// <summary>Register an independent singleton whose key is also its options name.</summary>
    public static IServiceCollection AddKeyedSaEcho(this IServiceCollection services, string key, Action<EchoBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key, Action<EchoBuilder>? configure)
        => MediaRegistration.Register<EchoSeparator>(services, key, () =>
        {
            var builder = new EchoBuilder();
            configure?.Invoke(builder);
            var options = services.AddOptions<EchoOptions>(key ?? Options.DefaultName);
            if (builder.Section is { } section) options.BindConfiguration(section);
            foreach (var action in builder.Actions) action(options);
            options
                .Validate(o => Enum.IsDefined(o.Processing), "Invalid Processing.")
                .Validate(o => double.IsFinite(o.DominanceThresholdDb), "Invalid DominanceThresholdDb.")
                .Validate(o => double.IsFinite(o.SpectralMaskPower) && o.SpectralMaskPower > 0, "Invalid SpectralMaskPower.")
                .Validate(o => o.MaskFloor is >= 0 and <= 1, "Invalid MaskFloor.")
                .ValidateOnStart();

            services.AddKeyedSingleton(key, (sp, _) => new EchoSeparator(MediaRegistration.Settings<EchoOptions>(sp, key)));
        });
}
