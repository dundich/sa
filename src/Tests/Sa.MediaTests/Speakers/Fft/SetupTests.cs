using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media.Speakers;
using Sa.Media.Speakers.Fft;

namespace Sa.MediaTests.Speakers.Fft;

public sealed class SetupTests
{
    private static Task ValidateAsync(IServiceProvider provider)
    {
#if NET11_0_OR_GREATER
        return provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestContext.Current.CancellationToken);
#else
        provider.GetRequiredService<IStartupValidator>().Validate();
        return Task.CompletedTask;
#endif
    }

    [Fact]
    public async Task Defaults_DoNotRequireConfiguration()
    {
        using var provider = new ServiceCollection().AddSaFft().BuildServiceProvider();
        await ValidateAsync(provider);
        var settings = provider.GetRequiredService<IOptions<FftOptions>>().Value;
        Assert.Equal(72, settings.MinPitchHz);
        Assert.Equal(360, settings.MaxPitchHz);
        Assert.Equal(35, settings.GateDepthDb);
        Assert.Equal(0.30, settings.TimbreWeight);
        Assert.Equal(7, settings.SwitchPenalty);
        Assert.True(settings.SeparateOverlaps);
        Assert.Same(provider.GetRequiredService<ISpeakerSeparator>(), provider.GetRequiredService<ISpeakerSeparator>());
    }

    [Fact]
    public async Task DefaultPaths_BindInterfaceAndNamedSettingsWithoutExplicitSection()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sa:Media:Speakers:Fft:GateDepthDb"] = "44",
            ["Sa:Media:Speakers:Fft:phone:TimbreWeight"] = "0.5",
            ["Sa:Media:Speakers:Fft:phone:SwitchPenalty"] = "8",
            ["Sa:Media:Speakers:Fft:custom:GateDepthDb"] = "18",
            ["Other:GateDepthDb"] = "25"
        }).Build();
        using var provider = new ServiceCollection().AddSingleton<IConfiguration>(config)
            .AddSaFft()
            .AddKeyedSaFft("phone", o => o.SwitchPenalty = 6)
            .AddKeyedSaFft("custom", sectionPath: "Other")
            .BuildServiceProvider();
        await ValidateAsync(provider);

        var normal = provider.GetRequiredService<ISpeakerSeparator>();
        var phone = provider.GetRequiredKeyedService<ISpeakerSeparator>("phone");
        Assert.NotSame(normal, phone);
        Assert.Equal(44, provider.GetRequiredService<IOptions<FftOptions>>().Value.GateDepthDb);
        var settings = provider.GetRequiredKeyedService<IOptions<FftOptions>>("phone").Value;
        Assert.Equal(35, settings.GateDepthDb);
        Assert.Equal(0.5, settings.TimbreWeight);
        Assert.Equal(6, settings.SwitchPenalty);
        Assert.Equal(25, provider.GetRequiredKeyedService<IOptions<FftOptions>>("custom").Value.GateDepthDb);
    }

    [Fact]
    public async Task Profiles_BindIndependentSectionsBeforeApplyingOverrides()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audio:Main:GateDepthDb"] = "33",
            ["Audio:Calls:MinPitchHz"] = "90",
            ["Audio:Calls:MaxPitchHz"] = "300",
            ["Audio:Calls:TimbreWeight"] = "0.5",
            ["Audio:Calls:SwitchPenalty"] = "8",
            ["Audio:Calls:SeparateOverlaps"] = "false"
        }).Build();
        using var provider = new ServiceCollection().AddSingleton<IConfiguration>(config)
            .AddKeyedSaFft("phone", o => o.SwitchPenalty = 6, sectionPath: "Audio:Calls")
            .AddSaFft(sectionPath: "Audio:Main")
            .AddKeyedSaFft("Phone", o => o.GateDepthDb = 50)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await ValidateAsync(provider);

        var settings = provider.GetRequiredKeyedService<IOptions<FftOptions>>("phone").Value;
        Assert.Same(settings, provider.GetRequiredService<IOptionsMonitor<FftOptions>>().Get("phone"));
        Assert.Equal(90, settings.MinPitchHz);
        Assert.Equal(300, settings.MaxPitchHz);
        Assert.Equal(0.5, settings.TimbreWeight);
        Assert.Equal(6, settings.SwitchPenalty);
        Assert.False(settings.SeparateOverlaps);
        Assert.Equal(35, settings.GateDepthDb);
        Assert.Equal(33, provider.GetRequiredService<IOptions<FftOptions>>().Value.GateDepthDb);
        Assert.Equal(50, provider.GetRequiredKeyedService<IOptions<FftOptions>>("Phone").Value.GateDepthDb);
        var phone = provider.GetRequiredKeyedService<ISpeakerSeparator>("phone");
        Assert.Same(phone, provider.GetRequiredKeyedService<ISpeakerSeparator>("phone"));
        Assert.NotSame(phone, provider.GetRequiredKeyedService<ISpeakerSeparator>("Phone"));
        Assert.NotSame(phone, provider.GetRequiredService<ISpeakerSeparator>());
    }

    [Fact]
    public void Registration_RejectsBlankKeysAndPathsAndDuplicateProfiles()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.AddKeyedSaFft(" "));
        Assert.Throws<ArgumentException>(() => services.AddKeyedSaFft("phone", sectionPath: " "));
        Assert.Throws<ArgumentException>(() => services.AddSaFft(sectionPath: ""));
        Assert.Empty(services);
        services.AddSaFft().AddKeyedSaFft("phone");
        int count = services.Count;
        Assert.Throws<InvalidOperationException>(() => services.AddSaFft());
        Assert.Throws<InvalidOperationException>(() => services.AddKeyedSaFft("phone"));
        Assert.Equal(count, services.Count);
    }

    [Fact]
    public async Task InvalidNamedProfile_FailsAtStartupWithoutAffectingDefault()
    {
        using var provider = new ServiceCollection().AddSaFft()
            .AddKeyedSaFft("broken", o => o.MinPitchHz = 300)
            .BuildServiceProvider();
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => ValidateAsync(provider));
        Assert.Equal("broken", error.OptionsName);
        Assert.Contains(nameof(FftOptions.MinPitchHz), error.Message, StringComparison.Ordinal);
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredKeyedService<ISpeakerSeparator>("broken"));
        Assert.NotNull(provider.GetRequiredService<ISpeakerSeparator>());
    }

    [Theory]
    [InlineData(70, 360, 35, 0.3, 7)]
    [InlineData(73, 360, 35, 0.3, 7)]
    [InlineData(72, 362, 35, 0.3, 7)]
    [InlineData(72, 359, 35, 0.3, 7)]
    [InlineData(180, 190, 35, 0.3, 7)]
    [InlineData(72, 360, 11, 0.3, 7)]
    [InlineData(72, 360, 121, 0.3, 7)]
    [InlineData(72, 360, 35, double.NaN, 7)]
    [InlineData(72, 360, 35, 1.1, 7)]
    [InlineData(72, 360, 35, 0.3, double.PositiveInfinity)]
    [InlineData(72, 360, 35, 0.3, -1)]
    public void InvalidSettings_RejectDefaultAndKeyedSeparators(int min, int max, int depth, double weight, double penalty)
    {
        void Configure(FftOptions settings)
        {
            settings.MinPitchHz = min;
            settings.MaxPitchHz = max;
            settings.GateDepthDb = depth;
            settings.TimbreWeight = weight;
            settings.SwitchPenalty = penalty;
        }

        using var provider = new ServiceCollection()
            .AddSaFft(Configure)
            .AddKeyedSaFft("invalid", Configure)
            .BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredKeyedService<ISpeakerSeparator>("invalid"));
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<ISpeakerSeparator>());
    }
}
