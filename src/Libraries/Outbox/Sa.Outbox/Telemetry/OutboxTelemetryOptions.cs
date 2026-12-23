namespace Sa.Outbox.Telemetry;

/// <summary>
/// Names and switches of the activities the outbox emits.
/// </summary>
/// <remarks>
/// <para>
/// Every name is optional. When a name is <see langword="null"/>
/// it is composed at runtime as <c>{ApplicationName}.&lt;suffix&gt;</c>, so two applications that share
/// one trace backend stay distinguishable without any configuration:
/// <c>Billing.Api.Sa.Outbox</c>, <c>Billing.Api.outbox.publish</c>, and so on.
/// </para>
/// <para>
/// <see cref="ApplicationName"/> itself defaults to the runtime assembly name — the entry assembly
/// of the process, or the application domain name when there is no entry assembly (a library loaded
/// into a native or test host).
/// </para>
/// <para>
/// The resolved source name must also be passed to the tracer provider
/// (<c>AddSource("Billing.Api.Sa.Outbox")</c> or <c>AddSource(telemetry.Names.SourceName)</c>);
/// without a listener consumer propagation requires <see cref="PropagateWithoutListener"/>.
/// </para>
/// </remarks>
public sealed class OutboxTelemetryOptions
{
    /// <summary>
    /// The application name the default names are prefixed with. <see langword="null"/> — the
    /// default — resolves it from the runtime assembly.
    /// </summary>
    public string? ApplicationName { get; set; }

    /// <summary>
    /// The name of the <see cref="System.Diagnostics.ActivitySource"/> the outbox emits on.
    /// Defaults to <c>{ApplicationName}.Sa.Outbox</c>.
    /// </summary>
    public string? SourceName { get; set; }

    /// <summary>
    /// The name of the <see cref="System.Diagnostics.Metrics.Meter"/> the outbox records metrics on.
    /// Defaults to <c>{ApplicationName}.Sa.Outbox</c>.
    /// </summary>
    /// <remarks>
    /// The value must also be passed to the meter provider (<c>AddMeter("Billing.Api.Sa.Outbox")</c>
    /// or <c>AddMeter(telemetry.Names.MeterName)</c>); without a listener the instruments record
    /// nothing and the backlog gauges never query the storage.
    /// </remarks>
    public string? MeterName { get; set; }

    /// <summary>
    /// The name of the span covering one publish call. Defaults to
    /// <c>{ApplicationName}.outbox.publish</c>.
    /// </summary>
    public string? PublishSpanName { get; set; }

    /// <summary>
    /// The name of the storage span covering one bulk write. Defaults to
    /// <c>{ApplicationName}.outbox.store</c>.
    /// </summary>
    public string? StoreSpanName { get; set; }

    /// <summary>
    /// The name of the per-message span a consumer opens with
    /// <see cref="OutboxTelemetry.StartConsume{TMessage}(IOutboxContext{TMessage})"/>.
    /// Defaults to <c>{ApplicationName}.outbox.message</c>.
    /// </summary>
    public string? MessageSpanName { get; set; }

    /// <summary>
    /// Whether the outbox emits spans through its activity source. Defaults to <see langword="true"/>. Turning it
    /// off keeps the listener (and its sampling cost) away from the publish and delivery paths.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Starts a consumer activity for each single consumer call and for batch consumers with MaxBatchSize = 1.
    /// Set to false if those consumers already call StartConsume manually.
    /// </summary>
    public bool AutoStartConsumerSpan { get; set; } = true;

    /// <summary>
    /// Restore a persisted trace for HTTP and republishing even when no consumer span is created
    /// (including when Enabled is false). Opting in allocates a fallback Activity per message.
    /// </summary>
    public bool PropagateWithoutListener { get; set; }

    /// <summary>
    /// Sets the one prefix every derived name is composed from — the shorthand for
    /// <see cref="ApplicationName"/>.
    /// </summary>
    /// <example>
    /// <code>
    /// services.AddOutboxTelemetry(o => o.WithPrefix("Billing.Api"));
    /// // source: Billing.Api.Sa.Outbox, publish: Billing.Api.outbox.publish, ...
    /// </code>
    /// </example>
    /// <param name="prefix">The application name, for example the assembly or service name.</param>
    /// <returns>The same instance, so the call can chain or stand alone in a configure lambda.</returns>
    /// <remarks>
    /// Names set explicitly (<see cref="SourceName"/>, <see cref="PublishSpanName"/>, ...) are not
    /// touched: an explicit name is a deliberate override. Set them after this call to keep the
    /// prefix plus a custom suffix.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="prefix"/> is null, empty or whitespace.</exception>
    public OutboxTelemetryOptions WithPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        ApplicationName = prefix.Trim();
        return this;
    }

    /// <summary>
    /// Rejects blank names, so a misconfigured registration fails once at startup instead of
    /// emitting activities nobody can find. <see langword="null"/> is valid: it means "derive it".
    /// </summary>
    internal void Validate()
    {
        EnsureName(ApplicationName, nameof(ApplicationName));
        EnsureName(SourceName, nameof(SourceName));
        EnsureName(MeterName, nameof(MeterName));
        EnsureName(PublishSpanName, nameof(PublishSpanName));
        EnsureName(StoreSpanName, nameof(StoreSpanName));
        EnsureName(MessageSpanName, nameof(MessageSpanName));
    }

    private static void EnsureName(string? value, string propertyName)
    {
        if (value is null || !string.IsNullOrWhiteSpace(value))
            return;

        throw new ArgumentException(
            $"{propertyName} must not be empty or whitespace. Leave it null to derive the name " +
            "from the runtime assembly, or set a non-blank value.",
            propertyName);
    }
}
