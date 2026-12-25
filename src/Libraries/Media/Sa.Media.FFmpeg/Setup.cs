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
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(FFmpegRegistration)))
            throw new InvalidOperationException("FFmpeg has already been registered in this service collection.");

        var builder = new FFmpegBuilder();
        configure?.Invoke(builder);

        int start = services.Count;
        try
        {
            services.AddSingleton(new FFmpegRegistration());
            var options = services.AddOptions<FFmpegOptions>();
            if (builder.ConfigSectionPath is { } section) options.BindConfiguration(section);
            options.PostConfigure(static o => o.Normalize());
            foreach (var action in builder.SettingsActions) action(options);
            options.PostConfigure(static o => o.Normalize()).ValidateOnStart();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FFmpegOptions>, FFmpegOptionsValidator>());
            RegisterServices(services);
            return services;
        }
        catch
        {
            // A failed options callback must not consume the registration or leave its configuration behind.
            while (services.Count > start) services.RemoveAt(services.Count - 1);
            throw;
        }
    }

    private static void RegisterServices(IServiceCollection services)
    {
        services.TryAddSingleton<IProcessExecutor, ProcessExecutor>();
        services.TryAddSingleton<IFFmpegLocator, FFmpegLocator>();
        services.TryAddSingleton(sp => new FFmpegExecutorFactory(
            sp.GetRequiredService<IOptions<FFmpegOptions>>().Value with { },
            sp.GetRequiredService<IFFmpegLocator>(),
            sp.GetRequiredService<IProcessExecutor>(),
            sp.GetService<ILoggerFactory>()));
        services.TryAddSingleton(sp => sp.GetRequiredService<FFmpegExecutorFactory>().CreateEncoder());
        services.TryAddSingleton(sp => sp.GetRequiredService<FFmpegExecutorFactory>().CreateProbe());
        services.TryAddSingleton<IPcmS16LeChannelManipulator>(sp => new PcmS16LeChannelManipulator(
            sp.GetRequiredService<IFFmpegExecutor>(), sp.GetRequiredService<IFFprobeExecutor>,
            sp.GetRequiredService<FFmpegExecutorFactory>().WritableDirectory));
        services.TryAddSingleton(sp => new FFmpegClient(sp.GetRequiredService<IFFmpegExecutor>,
            sp.GetRequiredService<IFFprobeExecutor>, sp.GetRequiredService<IPcmS16LeChannelManipulator>, null));
    }

    private sealed class FFmpegRegistration;
}
