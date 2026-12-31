using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Speakers.Onix.Configuration;

namespace Sa.Media.Speakers.Onix;

/// <summary>Registers two-speaker separation with local ONNX models.</summary>
public static class Setup
{
    /// <summary>Register the default separator using local ONNX models and Media:Speakers:Onix settings.</summary>
    public static IServiceCollection AddSaOnixSpeakers(this IServiceCollection services,
        Action<OnixSpeakerOptions>? configure = null, string? sectionPath = null)
        => services.AddSaSpeakers(builder => OnixSpeakerConfigurator.ConfigureLocalModels(builder, configure, sectionPath));

    /// <summary>Register an independent named separator with its own local ONNX sessions.</summary>
    public static IServiceCollection AddKeyedSaOnixSpeakers(this IServiceCollection services, string key,
        Action<OnixSpeakerOptions>? configure = null, string? sectionPath = null)
        => services.AddKeyedSaSpeakers(key, builder => OnixSpeakerConfigurator.ConfigureLocalModels(builder, configure, sectionPath));

    /// <summary>Register a singleton separator with custom model factories.</summary>
    internal static IServiceCollection AddSaSpeakers(this IServiceCollection services, Action<SpeakerBuilder> configure)
        => Register(services, null, configure);

    /// <summary>Register an independent singleton whose key is also its options name.</summary>
    internal static IServiceCollection AddKeyedSaSpeakers(this IServiceCollection services, string key, Action<SpeakerBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key, Action<SpeakerBuilder> configure)
        => MediaRegistration.Register<ISpeakerSeparator>(services, key, () =>
        {
            var builder = new SpeakerBuilder();
            ArgumentNullException.ThrowIfNull(configure);
            configure(builder);
            if (builder.Segmentation == null || builder.Embedding == null || builder.Separation == null)
                throw new InvalidOperationException("Configure segmentation, embedding and separation models.");
            OnixSpeakerConfigurator.RegisterOptions(services, key, builder);
            RegisterModels(services, key, builder);
        });

    private static void RegisterModels(IServiceCollection services, string? key, SpeakerBuilder builder)
    {
        // Private keys isolate the three roles from unrelated ISpeakerModel registrations.
        object group = new();
        services.AddKeyedSingleton(group, (sp, _) => MediaRegistration.Settings<OnixSpeakerOptions>(sp, key).Copy());
        services.AddKeyedSingleton(group, (sp, _) => new SemaphoreSlim(sp.GetRequiredKeyedService<OnixSpeakerOptions>(group).MaxConcurrentSeparations));

        object AddModel(Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel> factory)
        {
            object role = new();
            services.AddKeyedSingleton(role, (sp, _) => factory(sp, sp.GetRequiredKeyedService<OnixSpeakerOptions>(group).Copy()));
            return role;
        }

        object segmentation = AddModel(builder.Segmentation!);
        object embedding = AddModel(builder.Embedding!);
        object separation = AddModel(builder.Separation!);
        services.AddKeyedSingleton<ISpeakerSeparator>(key, (sp, _) => new TwoSpeakerSeparator(
            sp.GetRequiredKeyedService<ISpeakerModel>(segmentation),
            sp.GetRequiredKeyedService<ISpeakerModel>(embedding),
            sp.GetRequiredKeyedService<ISpeakerModel>(separation),
            sp.GetRequiredKeyedService<SemaphoreSlim>(group)));
    }
}
