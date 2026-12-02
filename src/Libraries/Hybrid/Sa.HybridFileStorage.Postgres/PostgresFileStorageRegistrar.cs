using Microsoft.Extensions.DependencyInjection;
using Sa.HybridFileStorage.Domain;
using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>
/// The one place that knows how the PostgreSQL provider is registered: every public
/// <c>AddSaPostgreSqlFileStorage</c> overload in <see cref="Setup"/> delegates here — the per-key
/// duplicate guard and the order of the options pipeline, the keyed partitional module and the
/// <see cref="IFileStorage"/> descriptors.
/// </summary>
/// <remarks>
/// Registration is <b>keyed</b>: every call registers one storage under its own key, with its own
/// named options instance, its own partitional module (and therefore its own retention) and its own
/// keyed <see cref="IFileStorage"/>. The same instance is also aliased as an unkeyed
/// <see cref="IFileStorage"/>, so the hybrid container's failover chain picks it up without extra
/// wiring — several registrations are tried in registration order and the first success ends the
/// operation.
/// <para>
/// The three collaborators keep the orchestration readable: <see cref="PostgresFileStorageOptionsPipeline"/>
/// owns the options ordering, <see cref="PostgresFileStorageModuleRegistration"/> owns the
/// partitional module/schedules, and <see cref="PostgresFileStorageFactory"/> owns the runtime
/// resolution order.
/// </para>
/// </remarks>
internal static class PostgresFileStorageRegistrar
{
    /// <summary>
    /// Performs the shared registration logic for all <c>AddSaPostgreSqlFileStorage</c>
    /// overloads.
    /// </summary>
    public static IPartConfiguration Register(
        IServiceCollection services,
        string key,
        Action<IPostgresFileStorageBuilder>? configure,
        PostgresFileStorageOptions? instance)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        // One registration per key: a second call would collide on the named options instance, the
        // keyed partitional module (its schedules and jobs) and the keyed IFileStorage descriptor.
        if (services.Any(d =>
                d.ServiceType == typeof(PostgresFileStorageRegistration) && Equals(d.ServiceKey, key)))
        {
            throw new InvalidOperationException(
                $"A PostgreSQL file storage with key \"{key}\" is already registered in this service " +
                "collection. Registration keys must be unique — pick another key for the second " +
                "instance.");
        }

        // The partitional module lives in its own key namespace, derived from the storage key, so a
        // file storage never collides with a user-registered partitional module that happens to use
        // the same key.
        string moduleKey = ModuleKey(key);

        // The builder channel: invoke the callback first, so the section path it records shapes the
        // options pipeline below.
        PostgresFileStorageBuilder? builder = null;

        if (instance is null && configure is not null)
        {
            builder = new PostgresFileStorageBuilder();
            configure(builder);
        }

        // One registration, one named options instance, named after the registration key (unique by
        // the guard above and readable in diagnostics).
        string optionsName = key;
        Func<IServiceProvider, PostgresFileStorageOptions> readOptions =
            PostgresFileStorageOptionsPipeline.Register(services, optionsName, builder, instance);

        IPartConfiguration partConfig = PostgresFileStorageModuleRegistration.Register(
            services,
            key,
            moduleKey,
            readOptions);

        // Register the keyed IFileStorage — resolvable by key — and alias it as an unkeyed
        // IFileStorage, which is what the hybrid container collects via
        // sp.GetServices<IFileStorage>() and orders into the failover chain.
        services.AddKeyedSingleton<IFileStorage>(key, (sp, _) => PostgresFileStorageFactory.Create(
            sp,
            key,
            moduleKey,
            readOptions));
        services.AddSingleton<IFileStorage>(sp => sp.GetRequiredKeyedService<IFileStorage>(key));

        services.AddKeyedSingleton(key, new PostgresFileStorageRegistration(key, moduleKey, optionsName, partConfig));

        return partConfig;
    }

    /// <summary>
    /// The partitional module key of a file-storage registration: the namespaced, derived identity
    /// that keeps the storage's own module apart from any user-registered module.
    /// </summary>
    public static string ModuleKey(string key)
        => $"{nameof(PostgresFileStorage)}:{key}";
}
