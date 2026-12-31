using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Sa.Media.Speakers.Onix;

/// <summary>Registers local CPU inference for two-speaker separation.</summary>
public static class Setup
{
    private const string DefaultSection = "Media:Speakers:Onix";

    /// <summary>Register the default separator using local ONNX models and Media:Speakers:Onix settings.</summary>
    public static IServiceCollection AddSaOnixSpeakers(this IServiceCollection services, Action<SpeakerBuilder>? configure = null)
        => services.AddSaSpeakers(builder => Configure(builder, configure));

    /// <summary>Register an independent named separator with its own local ONNX sessions.</summary>
    public static IServiceCollection AddKeyedSaOnixSpeakers(this IServiceCollection services, string key, Action<SpeakerBuilder>? configure = null)
        => services.AddKeyedSaSpeakers(key, builder => Configure(builder, configure));

    private static void Configure(SpeakerBuilder builder, Action<SpeakerBuilder>? configure)
    {
        builder.UseSegmentation(static (_, o) => Create(o, "segmentation"))
            .UseEmbedding(static (_, o) => Create(o, "embedding"))
            .UseSeparation(static (_, o) => Create(o, "sepformer"));
        configure?.Invoke(builder);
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

    private static CpuModel Create(SpeakerOptions options, string name)
        => new(options.ModelsDirectory, name, options.CacheDirectory, options.Threads);
}
