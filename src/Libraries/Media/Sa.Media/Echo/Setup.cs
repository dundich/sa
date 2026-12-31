using Microsoft.Extensions.Configuration.Binder.SourceGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media.Echo;

/// <summary>Dependency injection for Echo.</summary>
public static class Setup
{
    /// <summary>Register a singleton IEchoSeparator with default options.</summary>
    public static IServiceCollection AddSaEcho(this IServiceCollection services, Action<EchoOptions>? configure = null, string? sectionPath = null)
        => Register(services, null, configure, sectionPath);

    /// <summary>Register an independent singleton whose key is also its options name.</summary>
    public static IServiceCollection AddKeyedSaEcho(this IServiceCollection services, string key, Action<EchoOptions>? configure = null, string? sectionPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure, sectionPath);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key, Action<EchoOptions>? configure, string? sectionPath)
        => MediaRegistration.Register<IEchoSeparator>(services, key, () =>
        {
            if (sectionPath != null) ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
            var options = services.AddOptions<EchoOptions>(key ?? Options.DefaultName);
            if (sectionPath != null) options.BindConfiguration(sectionPath);
            if (configure != null) options.Configure(configure);
            options
                .Validate(o => Enum.IsDefined(o.Processing), "Invalid Processing.")
                .Validate(o => double.IsFinite(o.DominanceThresholdDb), "Invalid DominanceThresholdDb.")
                .Validate(o => double.IsFinite(o.SpectralMaskPower) && o.SpectralMaskPower > 0, "Invalid SpectralMaskPower.")
                .Validate(o => o.MaskFloor is >= 0 and <= 1, "Invalid MaskFloor.")
                .ValidateOnStart();

            services.AddKeyedSingleton<IEchoSeparator>(key, (sp, _) => new EchoSeparator(MediaRegistration.Settings<EchoOptions>(sp, key)));
        });
}
