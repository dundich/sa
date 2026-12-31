using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media.Speakers.Onix.Configuration;

internal static class OnixSpeakerConfigurator
{
    private const string DefaultSection = "Media:Speakers:Onix";

    internal static void ConfigureLocalModels(SpeakerBuilder builder, Action<OnixSpeakerOptions>? configure, string? sectionPath)
    {
        builder.UseSegmentation(static (_, o) => Create(o, "segmentation"))
            .UseEmbedding(static (_, o) => Create(o, "embedding"))
            .UseSeparation(static (_, o) => Create(o, "sepformer"));
        if (sectionPath != null)
        {
            builder.FromConfiguration(sectionPath);
        }
        else
        {
            builder.Options(static options => options.Configure<IServiceProvider>(static (settings, provider) =>
            {
                if (provider.GetService<IConfiguration>() is { } configuration)
                    configuration.GetSection(DefaultSection).Bind(settings);
            }));
        }
        if (configure != null) builder.Configure(configure);
    }

    private static CpuModel Create(OnixSpeakerOptions options, string name)
        => new(options.ModelsDirectory, name, options.CacheDirectory, options.Threads);

    internal static void RegisterOptions(IServiceCollection services, string? key, SpeakerBuilder builder)
    {
        var options = services.AddOptions<OnixSpeakerOptions>(key ?? Options.DefaultName);
        if (builder.Section is { } section) options.BindConfiguration(section);
        foreach (var action in builder.Actions) action(options);
        options
            .Validate(o => o.Threads > 0 && o.Threads <= Environment.ProcessorCount, "Invalid Threads.")
            .Validate(o => o.MaxConcurrentSeparations > 0, "MaxConcurrentSeparations must be positive.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ModelsDirectory), "ModelsDirectory is required.")
            .Validate(o => o.CacheDirectory == null || !string.IsNullOrWhiteSpace(o.CacheDirectory), "Invalid CacheDirectory.")
            .ValidateOnStart();
    }
}
