using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Sa.Media.Speakers.Fft.Configuration;

internal static class FftConfigurator
{
    private const string DefaultSection = "Sa:Media:Speakers:Fft";

    internal static void RegisterOptions(IServiceCollection services, string? key,
        Action<FftOptions>? configure, string? sectionPath)
    {
        if (sectionPath is not null) ArgumentException.ThrowIfNullOrWhiteSpace(sectionPath);
        var options = services.AddOptions<FftOptions>(key ?? Options.DefaultName);
        BindSettings(options, key, sectionPath);
        if (configure is not null) options.Configure(configure);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FftOptions>, Validator>());
        options.ValidateOnStart();

        if (key is not null)
        {
            services.AddKeyedSingleton<IOptions<FftOptions>>(key, (sp, _) =>
                Options.Create(sp.GetRequiredService<IOptionsMonitor<FftOptions>>().Get(key)));
        }
    }

    private static void BindSettings(OptionsBuilder<FftOptions> options, string? key, string? sectionPath)
    {
        if (sectionPath is not null)
        {
            options.BindConfiguration(sectionPath);
            return;
        }

        string path = key is null ? DefaultSection : $"{DefaultSection}:{key}";
        options.Configure<IServiceProvider>((settings, provider) =>
        {
            if (provider.GetService<IConfiguration>() is { } configuration)
                configuration.GetSection(path).Bind(settings);
        });
    }

    private sealed class Validator : IValidateOptions<FftOptions>
    {
        public ValidateOptionsResult Validate(string? name, FftOptions options) => options.Validate();
    }
}
