namespace Sa.Configuration;

/// <summary>
/// When the first load of the dynamic layers happens.
/// </summary>
public enum SaDynamicInitialLoad
{
    /// <summary>
    /// No automatic load. The application calls
    /// <see cref="ISaConfigurationReloader.EnsureInitializedAsync"/> itself (typically right after
    /// <c>builder.Build()</c>). This is the default: no hosted service is registered.
    /// </summary>
    Explicit,

    /// <summary>
    /// A one-shot hosted hook loads the dynamic layers before the server starts accepting requests.
    /// A failure fails the host start.
    /// </summary>
    Hosted,

    /// <summary>
    /// The host starts immediately and the dynamic layers are loaded in the background. Useful when
    /// the database must not block startup; a failure is logged, not thrown.
    /// </summary>
    Background
}

/// <summary>
/// Options for <c>AddSaConfigurationRuntime</c>.
/// </summary>
public sealed class SaConfigurationRuntimeOptions
{
    /// <summary>
    /// When to perform the first dynamic load. Defaults to <see cref="SaDynamicInitialLoad.Explicit"/>.
    /// </summary>
    public SaDynamicInitialLoad InitialLoad { get; set; } = SaDynamicInitialLoad.Explicit;

    /// <summary>
    /// Enables periodic reloading of the dynamic layers. Off by default — no timer, no background
    /// work is registered unless this is switched on.
    /// </summary>
    public bool DynamicReload { get; set; }

    /// <summary>Period of the periodic reload. Defaults to 30 seconds.</summary>
    public TimeSpan DynamicReloadInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Delay before the first periodic reload. <see langword="null"/> means one full interval.</summary>
    public TimeSpan? DynamicReloadInitialDelay { get; set; }

    /// <summary>
    /// Validates the values that are only meaningful when <see cref="DynamicReload"/> is on.
    /// </summary>
    /// <remarks>
    /// A non-positive interval would make <c>PeriodicTimer</c> throw inside the background loop,
    /// where nobody observes it until shutdown; a negative initial delay is just as unusable.
    /// </remarks>
    internal void Validate()
    {
        if (!DynamicReload)
            return;

        if (DynamicReloadInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DynamicReloadInterval),
                DynamicReloadInterval,
                "DynamicReloadInterval must be greater than zero when DynamicReload is enabled.");
        }

        if (DynamicReloadInitialDelay is { } initialDelay && initialDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DynamicReloadInitialDelay),
                initialDelay,
                "DynamicReloadInitialDelay must not be negative.");
        }
    }
}
