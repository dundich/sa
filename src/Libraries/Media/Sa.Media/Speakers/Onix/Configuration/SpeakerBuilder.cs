using Microsoft.Extensions.Options;

namespace Sa.Media.Speakers.Onix.Configuration;

/// <summary>Fluent configuration for one Speaker registration.</summary>
internal sealed class SpeakerBuilder
{
    internal SpeakerBuilder() { }

    internal string? Section { get; private set; }
    internal List<Action<OptionsBuilder<OnixSpeakerOptions>>> Actions { get; } = [];

    /// <summary>Bind one configuration section before applying code overrides.</summary>
    public SpeakerBuilder FromConfiguration(string configSectionPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configSectionPath);
        if (Section != null) throw new InvalidOperationException("Only one section can be bound.");
        Section = configSectionPath;
        return this;
    }

    /// <summary>Apply settings after configuration binding.</summary>
    public SpeakerBuilder Configure(Action<OnixSpeakerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Options(builder => builder.Configure(configure));
    }

    /// <summary>Customize the Microsoft options pipeline.</summary>
    public SpeakerBuilder Options(Action<OptionsBuilder<OnixSpeakerOptions>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Actions.Add(configure);
        return this;
    }

    internal Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel>? Segmentation { get; private set; }

    /// <summary>Register the singleton segmentation model created and owned by the container.</summary>
    public SpeakerBuilder UseSegmentation(Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Segmentation != null) throw new InvalidOperationException("Segmentation already configured.");
        Segmentation = factory;
        return this;
    }

    internal Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel>? Embedding { get; private set; }

    /// <summary>Register the singleton embedding model created and owned by the container.</summary>
    public SpeakerBuilder UseEmbedding(Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Embedding != null) throw new InvalidOperationException("Embedding already configured.");
        Embedding = factory;
        return this;
    }

    internal Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel>? Separation { get; private set; }

    /// <summary>Register the singleton separation model created and owned by the container.</summary>
    public SpeakerBuilder UseSeparation(Func<IServiceProvider, OnixSpeakerOptions, ISpeakerModel> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Separation != null) throw new InvalidOperationException("Separation already configured.");
        Separation = factory;
        return this;
    }
}
