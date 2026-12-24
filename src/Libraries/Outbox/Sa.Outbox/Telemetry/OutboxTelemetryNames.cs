using System.Reflection;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// The names the outbox actually emits under, composed once from
/// <see cref="OutboxTelemetryOptions"/> and the runtime application name.
/// </summary>
/// <remarks>
/// <para>
/// Every name that was left <see langword="null"/> in the options is composed as
/// <c>{ApplicationName}.&lt;suffix&gt;</c>. The application name is, in order: the configured
/// <see cref="OutboxTelemetryOptions.ApplicationName"/>, the entry assembly name, the application
/// domain name. Two applications writing to one trace backend therefore stay distinguishable
/// without any registration code.
/// </para>
/// <para>
/// <see cref="SourceName"/> must be passed to the tracer provider
/// (<c>AddSource(telemetry.Names.SourceName)</c>) and <see cref="MeterName"/> to the meter provider
/// (<c>AddMeter(telemetry.Names.MeterName)</c>); without a listener on either, that signal is not
/// recorded at all. The span names only exist in this container and need not be repeated anywhere.
/// </para>
/// </remarks>
public sealed class OutboxTelemetryNames
{
    /// <summary>Default ActivitySource suffix after the application name.</summary>
    public const string SourceSuffix = "Sa.Outbox";
    /// <summary>Default Meter suffix after the application name.</summary>
    public const string MeterSuffix = "Sa.Outbox";
    internal const string PublishSuffix = "outbox.publish";
    internal const string StoreSuffix = "outbox.store";
    internal const string MessageSuffix = "outbox.message";

    internal OutboxTelemetryNames(OutboxTelemetryOptions options, string applicationName)
    {
        ApplicationName = applicationName;
        SourceName = options.SourceName ?? Compose(applicationName, SourceSuffix);
        MeterName = options.MeterName ?? Compose(applicationName, MeterSuffix);
        PublishSpanName = options.PublishSpanName ?? Compose(applicationName, PublishSuffix);
        StoreSpanName = options.StoreSpanName ?? Compose(applicationName, StoreSuffix);
        MessageSpanName = options.MessageSpanName ?? Compose(applicationName, MessageSuffix);
    }

    /// <summary>The prefix every derived name starts with.</summary>
    public string ApplicationName { get; }

    /// <summary>The name of the <see cref="System.Diagnostics.ActivitySource"/> the outbox emits on.</summary>
    public string SourceName { get; }

    /// <summary>
    /// The name of the <see cref="System.Diagnostics.Metrics.Meter"/> the outbox records metrics on.
    /// Pass it to the meter provider (<c>AddMeter(telemetry.Names.MeterName)</c>).
    /// </summary>
    public string MeterName { get; }

    /// <summary>The name of the span covering one publish call.</summary>
    public string PublishSpanName { get; }

    /// <summary>The name of the storage span covering one bulk write.</summary>
    public string StoreSpanName { get; }

    /// <summary>The name of the per-message consumer span.</summary>
    public string MessageSpanName { get; }

    /// <summary>
    /// Resolves the effective names for an options instance.
    /// </summary>
    /// <param name="options">
    /// The configured options; <see langword="null"/> means all defaults. Blank names are rejected.
    /// </param>
    /// <param name="applicationName">
    /// Overrides the runtime application name the defaults are prefixed with. When
    /// <see langword="null"/>, <see cref="OutboxTelemetryOptions.ApplicationName"/> is used, then the
    /// entry assembly name, then the application domain name.
    /// </param>
    /// <returns>The names the outbox will emit with.</returns>
    /// <exception cref="ArgumentException">A name is empty or whitespace, including a blank
    /// <paramref name="applicationName"/> override.</exception>
    public static OutboxTelemetryNames Resolve(
        OutboxTelemetryOptions? options = null,
        string? applicationName = null)
    {
        options ??= new OutboxTelemetryOptions();
        options.Validate();

        string resolvedApplication = applicationName
            ?? options.ApplicationName
            ?? ResolveApplicationName();

        if (string.IsNullOrWhiteSpace(resolvedApplication))
        {
            throw new ArgumentException(
                "The application name must not be empty or whitespace. Leave it null to derive the " +
                "name from the runtime assembly.",
                nameof(applicationName));
        }

        return new OutboxTelemetryNames(options, resolvedApplication.Trim());
    }

    /// <summary>
    /// The entry assembly name, or the application domain name when the library is loaded into a
    /// host that has no entry assembly (a native host or a test runner).
    /// </summary>
    internal static string ResolveApplicationName()
    {
        string? name = Assembly.GetEntryAssembly()?.GetName().Name;

        if (string.IsNullOrWhiteSpace(name))
            name = AppDomain.CurrentDomain.FriendlyName;

        return string.IsNullOrWhiteSpace(name) ? "Application" : name.Trim();
    }

    private static string Compose(string applicationName, string suffix)
        => $"{applicationName}.{suffix}";
}
