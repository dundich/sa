using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sa.Partitional.PostgreSql.Configuration;
using Sa.Schedule;

namespace Sa.Partitional.PostgreSql.Cleaning;

internal static class Setup
{
    static readonly Guid JobId = Guid.Parse("7da81411-9db7-4553-8e93-bd1f12d02b38");

    public static IServiceCollection AddPartCleaning(
        this IServiceCollection services,
        string? key = null,
        Action<IPartSettingsBuilder<PartitionCleanupSettings>>? configure = null)
    {
        string name = PartOptions.Name(key);

        // Named options instance per module; the order is fixed by PartOptions:
        // section → code → Options(...) actions → validation.
        PartOptions.Configure(services, name, BindFromConfiguration, configure);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<PartitionCleanupSettings>, PartCleanupScheduleSettingsValidator>());

        if (key is null)
        {
            services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<PartitionCleanupSettings>>().Value);
            services.TryAddSingleton<IPartitionCleanupService, PartCleanupService>();
        }
        else
        {
            services.TryAddKeyedSingleton(key, (sp, _) =>
                sp.GetRequiredService<IOptionsMonitor<PartitionCleanupSettings>>().Get(key));

            services.TryAddKeyedSingleton<IPartitionCleanupService>(key, (sp, _) => new PartCleanupService(
                sp.GetRequiredKeyedService<IPartRepository>(key),
                sp.GetRequiredKeyedService<PartitionCleanupSettings>(key),
                sp.GetRequiredKeyedService<ISqlBuilder>(key),
                sp.GetRequiredService<ILogger<PartCleanupService>>(),
                sp.GetService<TimeProvider>()));
        }

        RegisterScheduleJob(services, key);

        return services;
    }

    /// <summary>
    /// Concrete binder for <see cref="PartitionCleanupSettings"/>, called by the module's
    /// configurator. The call site names the settings type, which is what lets the configuration
    /// source generator bake the binding logic under Native AOT.
    /// </summary>
    private static void BindFromConfiguration(
        PartitionCleanupSettings options, IConfiguration configuration, string sectionPath)
        => configuration.GetSection(sectionPath).Bind(options);

    private static bool Disabled(IServiceProvider sp, string? key, PartitionCleanupSettings settings)
    {
        if (!settings.AsBackgroundJob) return true;
        var tables = key == null ? sp.GetRequiredService<ISqlBuilder>() : sp.GetRequiredKeyedService<ISqlBuilder>(key);
        return !tables.Tables.Any(static t => t.PartBy != null && t.Retention != null);
    }

    private static void RegisterScheduleJob(IServiceCollection services, string? key)
    {
        if (key is null)
        {
            services.AddSaSchedule(b => b
                .UseHostedService()
                .AddJob<PartCleanupJob>((sp, builder) =>
                {
                    builder.WithName("Cleanup job");

                    var settings = sp.GetRequiredService<PartitionCleanupSettings>();

                    builder
                        .WithInitialDelay(settings.InitialDelay)
                        .EveryTime(settings.ExecutionInterval)
                        // M5: only the expected stop is suppressed. A real failure is retried, logged
                        // and then aborts THIS job (the scheduler default would close the whole
                        // application, which is not a sane reaction to a failing DROP).
                        .ConfigureErrorHandling(berr => berr
                            .DoSuppressError(err => err is OperationCanceledException or TimeoutException)
                            .ThenAbortJob())
                    ;

                    if (Disabled(sp, key, settings))
                    {
                        builder.Disable();
                    }

                }, JobId)
            );
            return;
        }

        // Keyed module: see Migration/Setup.cs for the same wiring rationale — the job lives in
        // the module's own named schedule, carries a module-derived id/name and is registered
        // only once per key.
        Guid jobId = JobKeys.CleanupJobId(key);

        bool already = services.Any(d =>
            d.ServiceType == typeof(PartCleanupScheduleMarker)
            && Equals(d.ServiceKey, key));

        services.TryAddKeyedSingleton(key, new PartCleanupScheduleMarker());

        if (already) return;

        services.AddKeyedScoped(jobId, (sp, _) => new PartCleanupJob(
            sp.GetRequiredKeyedService<IPartitionCleanupService>(key)));

        services.AddSaSchedule(key, b => b
            .UseHostedService()
            .AddJob<PartCleanupJob>((sp, builder) =>
            {
                builder.WithName(JobKeys.CleanupJobName(key));

                var settings = sp.GetRequiredKeyedService<PartitionCleanupSettings>(key);

                builder
                    .WithInitialDelay(settings.InitialDelay)
                    .EveryTime(settings.ExecutionInterval)
                    .ConfigureErrorHandling(berr => berr
                        .DoSuppressError(err => err is OperationCanceledException or TimeoutException)
                        .ThenAbortJob())
                ;

                if (Disabled(sp, key, settings))
                {
                    builder.Disable();
                }

            }, jobId)
        );
    }
}

/// <summary>
/// Per-key sentinel guarding the cleanup job registration of a keyed module: a repeated
/// <c>ConfigureSaPartitional(key, ...)</c> call must merge settings but not duplicate the job.
/// </summary>
internal sealed class PartCleanupScheduleMarker
{
}
