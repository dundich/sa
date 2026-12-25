using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Sa.Data.PostgreSql;

/// <summary>
/// Resolves the <see cref="IPgDataSource"/> a (optionally keyed) consumer should use, without
/// requiring the consumer to own one.
/// </summary>
/// <remarks>
/// <para>
/// Resolution order:
/// <list type="number">
/// <item>the keyed <see cref="IPgDataSource"/> registered under <c>key</c> (an explicit
/// <c>AddSaPostgreSqlDataSource(key, ...)</c>, or a chained <c>AddDataSource(...)</c>);</item>
/// <item>the keyed <see cref="NpgsqlDataSource"/> under the same key;</item>
/// <item>the shared <see cref="IPgDataSource"/>;</item>
/// <item>the shared <see cref="NpgsqlDataSource"/>.</item>
/// </list>
/// </para>
/// <para>
/// The last step is what lets a consumer ride on an application-wide source registered by
/// <c>Npgsql.DependencyInjection</c> (<c>AddNpgsqlDataSource(...)</c>) or a hand-written
/// <c>services.AddSingleton&lt;NpgsqlDataSource&gt;(...)</c>, with no matching
/// <c>AddSaPostgreSqlDataSource</c> call. <see cref="IPgDataSource.Create(NpgsqlDataSource)"/> wraps
/// the source without taking ownership, so the wrapper is cheap and disposing it never closes the
/// borrowed pool.
/// </para>
/// <para>
/// A missing source altogether throws: at that point there is nothing to connect to, and failing with
/// a named exception on first resolve is better than an <c>ObjectDisposedException</c> or a null deep
/// inside a query.
/// </para>
/// </remarks>
public static class PgDataSourceResolver
{
    /// <summary>True for the same source or two Sa wrappers around the same pool. Does not compare connection strings.</summary>
    public static bool SharesPool(IPgDataSource first, IPgDataSource second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        return PgDataSource.SharesPool(first, second);
    }

    /// <summary>
    /// Resolves the data source for an optional key.
    /// </summary>
    /// <param name="serviceProvider">The service provider to resolve from.</param>
    /// <param name="key">
    /// The key of the consumer's own data source, or <c>null</c>/empty for the default one. The same
    /// key is used for the <see cref="NpgsqlDataSource"/> fallback.
    /// </param>
    /// <returns>The resolved <see cref="IPgDataSource"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="serviceProvider"/> is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when neither an <see cref="IPgDataSource"/> nor an <see cref="NpgsqlDataSource"/> is
    /// registered.
    /// </exception>
    public static IPgDataSource Resolve(IServiceProvider serviceProvider, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        var hasKey = !string.IsNullOrEmpty(key);

        if (TryResolve(serviceProvider, key, out IPgDataSource? source) && source is not null) return source;

        throw new InvalidOperationException(
            "No IPgDataSource is registered" +
            (hasKey ? $" for key \"{key}\"" : "") +
            " and no NpgsqlDataSource is registered" +
            (hasKey ? $" for key \"{key}\" or without a key" : "") +
            " in the service collection. Register one with AddSaPostgreSqlDataSource(...), " +
            "AddNpgsqlDataSource(...), or services.AddSingleton<NpgsqlDataSource>(...).");
    }

    /// <summary>
    /// Tries to resolve the data source for an optional key, without throwing when the container
    /// simply has none.
    /// </summary>
    /// <remarks>
    /// Exists for callers that treat a missing source as "not configured yet" rather than as an
    /// error — a schema default, for instance, when the same registration is also used without a
    /// database (unit tests, a design-time tool). A <em>registered</em> source is still returned
    /// through its normal factory, so its own failures (such as options validation) surface exactly
    /// as they do from <see cref="Resolve"/>.
    /// </remarks>
    /// <param name="serviceProvider">The service provider to resolve from.</param>
    /// <param name="key">The key of the consumer's own data source, or <c>null</c>/empty for the default one.</param>
    /// <param name="dataSource">The resolved source, or <c>null</c> when the container has none.</param>
    /// <returns><see langword="true"/> when a source was resolved.</returns>
    public static bool TryResolve(IServiceProvider serviceProvider, string? key, out IPgDataSource? dataSource)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);

        if (!string.IsNullOrEmpty(key))
        {
            dataSource = serviceProvider.GetKeyedService<IPgDataSource>(key);
            if (dataSource is not null) return true;
            if (serviceProvider.GetKeyedService<NpgsqlDataSource>(key) is { } keyed)
            {
                dataSource = IPgDataSource.Create(keyed);
                return true;
            }
        }

        dataSource = serviceProvider.GetService<IPgDataSource>();
        if (dataSource is null && serviceProvider.GetService<NpgsqlDataSource>() is { } shared)
        {
            dataSource = IPgDataSource.Create(shared);
        }

        return dataSource is not null;
    }
}
