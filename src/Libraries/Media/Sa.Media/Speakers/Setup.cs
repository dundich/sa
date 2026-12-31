using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Binder.SourceGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media.Speakers;

/// <summary>Dependency injection for Speakers.</summary>
public static class Setup
{
    private const string DefaultSection = "Media:Speakers:Onix";

    /// <summary>Register a singleton separator. By default bind Media:Speakers:Onix if configuration is available.</summary>
    public static IServiceCollection AddSaSpeakers(this IServiceCollection services, Action<SpeakerBuilder> configure)
        => Register(services, null, configure);

    /// <summary>Register an independent singleton whose key is also its options name.</summary>
    public static IServiceCollection AddKeyedSaSpeakers(this IServiceCollection services, string key, Action<SpeakerBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure);
    }

    private static IServiceCollection Register(IServiceCollection services, string? key, Action<SpeakerBuilder> configure)
        => MediaRegistration.Register<TwoSpeakerSeparator>(services, key, () =>
        {
            var builder = new SpeakerBuilder();
            ArgumentNullException.ThrowIfNull(configure);
            configure(builder);
            if (builder.Segmentation == null || builder.Embedding == null || builder.Separation == null)
                throw new InvalidOperationException("Configure segmentation, embedding and separation models.");
            var options = services.AddOptions<SpeakerOptions>(key ?? Options.DefaultName);
            if (builder.Section is { } section)
            {
                options.BindConfiguration(section);
            }
            else
            {
                // A plain ServiceCollection can also be used without IConfiguration.
                options.Configure<IServiceProvider>(static (settings, provider) =>
                {
                    if (provider.GetService<IConfiguration>() is { } configuration)
                        configuration.GetSection(DefaultSection).Bind(settings);
                });
            }
            foreach (var action in builder.Actions) action(options);
            options
                .Validate(o => o.Threads > 0 && o.Threads <= Environment.ProcessorCount, "Invalid Threads.")
                .Validate(o => o.MaxConcurrentSeparations > 0, "MaxConcurrentSeparations must be positive.")
                .Validate(o => !string.IsNullOrWhiteSpace(o.ModelsDirectory), "ModelsDirectory is required.")
                .Validate(o => o.CacheDirectory == null || !string.IsNullOrWhiteSpace(o.CacheDirectory), "Invalid CacheDirectory.")
                .ValidateOnStart();

            RegisterModels(services, key, builder);
        });

    private static void RegisterModels(IServiceCollection services, string? key, SpeakerBuilder builder)
    {
        // Private keys isolate the three roles from unrelated ISpeakerModel registrations.
        object group = new();
        services.AddKeyedSingleton(group, (sp, _) => MediaRegistration.Settings<SpeakerOptions>(sp, key).Copy());
        services.AddKeyedSingleton(group, (sp, _) => new SemaphoreSlim(sp.GetRequiredKeyedService<SpeakerOptions>(group).MaxConcurrentSeparations));

        object AddModel(Func<IServiceProvider, SpeakerOptions, ISpeakerModel> factory)
        {
            object role = new();
            services.AddKeyedSingleton(role, (sp, _) => factory(sp, sp.GetRequiredKeyedService<SpeakerOptions>(group).Copy()));
            return role;
        }

        object segmentation = AddModel(builder.Segmentation!);
        object embedding = AddModel(builder.Embedding!);
        object separation = AddModel(builder.Separation!);
        services.AddKeyedSingleton(key, (sp, _) => new TwoSpeakerSeparator(
            sp.GetRequiredKeyedService<ISpeakerModel>(segmentation),
            sp.GetRequiredKeyedService<ISpeakerModel>(embedding),
            sp.GetRequiredKeyedService<ISpeakerModel>(separation),
            sp.GetRequiredKeyedService<SemaphoreSlim>(group)));
    }
}
