using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sa.Media.Echo.Configuration;

internal static class EchoConfigurator
{
    internal static void RegisterOptions(IServiceCollection services, string? key,
        Action<EchoOptions>? configure, string? sectionPath)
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
    }
}
