using Microsoft.Extensions.Options;
using Sa.Media.Speakers.Onnx.Core;

namespace Sa.Media.Speakers.Onnx.Configuration;

/// <summary>Fluent configuration for one Speaker registration.</summary>
internal sealed class SpeakerBuilder
{
    internal SpeakerBuilder() { }

    internal string? Section { get; private set; }
    internal List<Action<OptionsBuilder<OnnxSpeakerOptions>>> Actions { get; } = [];

    /// <summary>Bind one configuration section before applying code overrides.</summary>
    public SpeakerBuilder FromConfiguration(string configSectionPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configSectionPath);
        if (Section != null) throw new InvalidOperationException("Only one section can be bound.");
        Section = configSectionPath;
        return this;
    }

    /// <summary>Apply settings after configuration binding.</summary>
    public SpeakerBuilder Configure(Action<OnnxSpeakerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Options(builder => builder.Configure(configure));
    }

    /// <summary>Customize the Microsoft options pipeline.</summary>
    public SpeakerBuilder Options(Action<OptionsBuilder<OnnxSpeakerOptions>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Actions.Add(configure);
        return this;
    }

    internal Func<IServiceProvider, OnnxSpeakerOptions, ISpeakerModel>? Segmentation { get; private set; }

    /// <summary>Register the singleton segmentation model created and owned by the container.</summary>
    public SpeakerBuilder UseSegmentation(Func<IServiceProvider, OnnxSpeakerOptions, ISpeakerModel> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Segmentation != null) throw new InvalidOperationException("Segmentation already configured.");
        Segmentation = factory;
        return this;
    }

    internal Func<IServiceProvider, OnnxSpeakerOptions, ISpeakerModel>? Embedding { get; private set; }

    /// <summary>Register the singleton embedding model created and owned by the container.</summary>
    public SpeakerBuilder UseEmbedding(Func<IServiceProvider, OnnxSpeakerOptions, ISpeakerModel> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Embedding != null) throw new InvalidOperationException("Embedding already configured.");
        Embedding = factory;
        return this;
    }

    internal Func<IServiceProvider, OnnxSpeakerOptions, ISpeakerModel>? Separation { get; private set; }

    /// <summary>Register the singleton separation model created and owned by the container.</summary>
    public SpeakerBuilder UseSeparation(Func<IServiceProvider, OnnxSpeakerOptions, ISpeakerModel> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (Separation != null) throw new InvalidOperationException("Separation already configured.");
        Separation = factory;
        return this;
    }
}
