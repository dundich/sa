using Microsoft.Extensions.Options;

namespace Sa.Media.Echo;

/// <summary>Fluent configuration for one Echo registration.</summary>
public sealed class EchoBuilder
{
    internal EchoBuilder() { }

    internal string? Section { get; private set; }
    internal List<Action<OptionsBuilder<EchoOptions>>> Actions { get; } = [];

    /// <summary>Bind one configuration section before applying code overrides.</summary>
    public EchoBuilder FromConfiguration(string configSectionPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configSectionPath);
        if (Section != null) throw new InvalidOperationException("Only one section can be bound.");
        Section = configSectionPath;
        return this;
    }

    /// <summary>Apply settings after configuration binding.</summary>
    public EchoBuilder Configure(Action<EchoOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return Options(builder => builder.Configure(configure));
    }

    /// <summary>Customize the Microsoft options pipeline.</summary>
    public EchoBuilder Options(Action<OptionsBuilder<EchoOptions>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Actions.Add(configure);
        return this;
    }
}
