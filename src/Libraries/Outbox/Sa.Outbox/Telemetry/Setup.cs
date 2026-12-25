using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Sa.Outbox.Telemetry;

/// <summary>
/// Registers the outbox activity source and its names.
/// </summary>
/// <remarks>
/// <c>AddSaOutbox</c> already registers the source, so calling this method is only required to
/// change the names or turn the spans off. Every name left unset is prefixed with the runtime
/// application name (<see cref="OutboxTelemetryNames.ApplicationName"/>), so two applications
/// sharing one backend stay distinguishable. The order of the two calls does not matter: the
/// options are read when the source is first resolved, not when it is registered.
/// </remarks>
public static class OutboxTelemetryExtensions
{
    /// <summary>Register optional provider settings. All configured providers must agree on shared telemetry.</summary>
    public static IServiceCollection AddSaOutboxProviderTelemetry(this IServiceCollection services,
        Func<IServiceProvider, OutboxTelemetryOptions?> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        return services.AddSingleton(sp =>
        {
            var options = factory(sp);
            options?.Validate();
            return new TelemetryConfiguration(options);
        });
    }

    /// <summary>
    /// Registers the outbox activity source and optionally configures the span names.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Configures the names and the switch. A name left <see langword="null"/> is derived from the
    /// runtime application name; <see cref="OutboxTelemetryNames.SourceName"/> must also be
    /// registered with the tracer provider, or the outbox emits nothing. A repeated call with a
    /// configure delegate replaces the previous options; a call without one leaves them untouched.
    /// </param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    /// <exception cref="ArgumentException">A configured name is empty or whitespace.</exception>
    public static IServiceCollection AddOutboxTelemetry(
        this IServiceCollection services,
        Action<OutboxTelemetryOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The options are resolved lazily, so a configure call that lands after AddSaOutbox still
        // wins without re-registering the source.
        services.TryAddSingleton(sp => new OutboxTelemetry(
            TelemetryConfiguration.Resolve(sp)));

        // The metrics sink shares the activity source's names (the prefix and the application name)
        // and is created on first resolve like the source, so a configure call that lands after
        // AddSaOutbox still wins.
        services.TryAddKeyedSingleton<Tuple<string, string>>("Sa.Outbox.Telemetry.Names", (sp, _) =>
        {
            var names = sp.GetRequiredService<OutboxTelemetry>().Names;
            return Tuple.Create(names.SourceName, names.MeterName);
        });
        services.TryAddSingleton<OutboxMetrics>();
        services.AddHostedService<OutboxMetricsHost>();

        if (configure is null) return services;

        OutboxTelemetryOptions options = new();
        configure(options);

        // Validated at registration: a blank span name would otherwise surface as a missing
        // activity in a backend, far from the call that caused it.
        options.Validate();

        services.RemoveAll<OutboxTelemetryOptions>().AddSingleton(options);
        return services;
    }
}

// The container owns the meter. Stopping the host only stops storage polling.
internal sealed class OutboxMetricsHost(OutboxMetrics metrics) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => metrics.StopAsync(cancellationToken);
}
