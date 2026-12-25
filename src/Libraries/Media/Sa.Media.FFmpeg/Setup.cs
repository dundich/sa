using Microsoft.Extensions.Configuration.Binder.SourceGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sa.Media.FFmpeg.Services;

namespace Sa.Media.FFmpeg;

/// <summary>DI registration for FFmpeg.</summary>
public static class Setup
{
    /// <summary>Registers one validated set of singleton services. Configuration binds before code overrides.</summary>
    public static IServiceCollection AddSaFFmpeg(this IServiceCollection services, Action<IFFmpegBuilder>? configure = null)
        => Register(services, null, configure);

    /// <summary>Registers independent singleton services with a nonblank, case-sensitive DI key and options name.</summary>
    public static IServiceCollection AddKeyedSaFFmpeg(this IServiceCollection services, string key,
        Action<IFFmpegBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key, Action<IFFmpegBuilder>? configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(FFmpegRegistration) && Equals(d.ServiceKey, key)))
        {
            string client = key is null ? "FFmpeg" : $"FFmpeg client '{key}'";
            throw new InvalidOperationException($"{client} has already been registered in this service collection.");
        }

        var builder = new FFmpegBuilder();
        configure?.Invoke(builder);

        int start = services.Count;
        try
        {
            if (key is null) services.AddSingleton(new FFmpegRegistration());
            else services.AddKeyedSingleton(key, new FFmpegRegistration());
            var options = services.AddOptions<FFmpegOptions>(key ?? Options.DefaultName);
            if (builder.ConfigSectionPath is { } section) options.BindConfiguration(section);
            options.PostConfigure(static o => o.Normalize());
            foreach (var action in builder.SettingsActions) action(options);
            options.PostConfigure(static o => o.Normalize()).ValidateOnStart();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FFmpegOptions>, FFmpegOptionsValidator>());
            RegisterServices(services, key);
            return services;
        }
        catch
        {
            // A failed options callback must not consume the registration or leave its configuration behind.
            while (services.Count > start) services.RemoveAt(services.Count - 1);
            throw;
        }
    }

    private static void RegisterServices(IServiceCollection services, string? key)
    {
        services.TryAddSingleton<IProcessExecutor, ProcessExecutor>();
        services.TryAddSingleton<IFFmpegLocator, FFmpegLocator>();
        TryAdd(services, key, sp => new FFmpegExecutorFactory(
            Snapshot(sp, key),
            key is null ? sp.GetRequiredService<IFFmpegLocator>() :
                sp.GetKeyedService<IFFmpegLocator>(key) ?? sp.GetRequiredService<IFFmpegLocator>(),
            sp.GetRequiredService<IProcessExecutor>(),
            sp.GetService<ILoggerFactory>()));
        TryAdd(services, key, sp => Resolve<FFmpegExecutorFactory>(sp, key).CreateEncoder());
        TryAdd(services, key, sp => Resolve<FFmpegExecutorFactory>(sp, key).CreateProbe());
        TryAdd<IPcmS16LeChannelManipulator>(services, key, sp => new PcmS16LeChannelManipulator(
            Resolve<IFFmpegExecutor>(sp, key), () => Resolve<IFFprobeExecutor>(sp, key),
            Resolve<FFmpegExecutorFactory>(sp, key).WritableDirectory));
        TryAdd(services, key, sp =>
        {
            // Validate and freeze settings now, but keep both executable lookups lazy and retryable.
            Resolve<FFmpegExecutorFactory>(sp, key);
            return new FFmpegClient(() => Resolve<IFFmpegExecutor>(sp, key),
                () => Resolve<IFFprobeExecutor>(sp, key),
                () => Resolve<IPcmS16LeChannelManipulator>(sp, key), null);
        });
    }

    // Default registrations also work with containers that do not implement IKeyedServiceProvider.
    private static void TryAdd<T>(IServiceCollection services, string? key, Func<IServiceProvider, T> factory) where T : class
    {
        if (key is null) services.TryAddSingleton(factory);
        else services.TryAddKeyedSingleton(key, (sp, _) => factory(sp));
    }

    private static T Resolve<T>(IServiceProvider provider, string? key) where T : class
        => key is null ? provider.GetRequiredService<T>() : provider.GetRequiredKeyedService<T>(key);

    private static FFmpegOptions Snapshot(IServiceProvider provider, string? key)
    {
        var settings = key is null
            ? provider.GetRequiredService<IOptions<FFmpegOptions>>().Value
            : provider.GetRequiredService<IOptionsMonitor<FFmpegOptions>>().Get(key);
        return settings with { };
    }

    private sealed class FFmpegRegistration;
}
