using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media.Speakers.Onix;

/// <summary>Registers two-speaker separation with local ONNX models.</summary>
public static class Setup
{
    private const string DefaultSection = "Media:Speakers:Onix";

    /// <summary>Register the default separator using local ONNX models and Media:Speakers:Onix settings.</summary>
    public static IServiceCollection AddSaOnixSpeakers(this IServiceCollection services, Action<OnixSpeakerOptions>? configure = null, string? sectionPath = null)
        => services.AddSaSpeakers(builder => Configure(builder, configure, sectionPath));

    /// <summary>Register an independent named separator with its own local ONNX sessions.</summary>
    public static IServiceCollection AddKeyedSaOnixSpeakers(this IServiceCollection services, string key, Action<OnixSpeakerOptions>? configure = null, string? sectionPath = null)
        => services.AddKeyedSaSpeakers(key, builder => Configure(builder, configure, sectionPath));

    /// <summary>Register a singleton separator with custom model factories.</summary>
    internal static IServiceCollection AddSaSpeakers(this IServiceCollection services, Action<SpeakerBuilder> configure)
        => Register(services, null, configure);

    /// <summary>Register an independent singleton whose key is also its options name.</summary>
    internal static IServiceCollection AddKeyedSaSpeakers(this IServiceCollection services, string key, Action<SpeakerBuilder> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return Register(services, key, configure);
    }

    private static void Configure(SpeakerBuilder builder, Action<OnixSpeakerOptions>? configure, string? sectionPath)
    {
        builder.UseSegmentation(static (_, o) => Create(o, "segmentation"))
            .UseEmbedding(static (_, o) => Create(o, "embedding"))
            .UseSeparation(static (_, o) => Create(o, "sepformer"));
        if (sectionPath != null) builder.FromConfiguration(sectionPath);
        if (configure != null) builder.Configure(configure);
        if (builder.Section == null)
        {
            // Apply optional configuration before fluent overrides, including for named options.
            builder.Actions.Insert(0, static options => options.Configure<IServiceProvider>(static (settings, provider) =>
            {
                if (provider.GetService<IConfiguration>() is { } configuration)
                    configuration.GetSection(DefaultSection).Bind(settings);
            }));
        }
    }

    private static CpuModel Create(OnixSpeakerOptions options, string name)
        => new(options.ModelsDirectory, name, options.CacheDirectory, options.Threads);

    private static IServiceCollection Register(IServiceCollection services, string? key, Action<SpeakerBuilder> configure)
        => MediaRegistration.Register<ISpeakerSeparator>(services, key, () =>
        {
            var builder = new SpeakerBuilder();
            ArgumentNullException.ThrowIfNull(configure);
            configure(builder);
            if (builder.Segmentation == null || builder.Embedding == null || builder.Separation == null)
                throw new InvalidOperationException("Configure segmentation, embedding and separation models.");
            var options = services.AddOptions<OnixSpeakerOptions>(key ?? Options.DefaultName);
            if (builder.Section is { } section)
            {
                options.BindConfiguration(section);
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
