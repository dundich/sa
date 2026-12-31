using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Sa.Data.PostgreSql;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.Partitional;

namespace Sa.Outbox.PostgreSql.Services.Plug;

/// <summary>
/// Fails host startup if distinct routes share a cursor or two PostgreSQL providers share tables.
/// </summary>
/// <remarks>
/// <para>
/// A provider's layout is its database identity (host, port, database), the schema and the table
/// names. Two providers with distinct schemas (the recommended multi-provider setup), or with a
/// distinct database, are independent and pass. Resolving the data source and the table settings
/// opens no connection: the connection string and the settings are local values.
/// </para>
/// <para>
/// This guard exists because the multi-provider feature makes the mistake possible, and because an
/// existing deployment adding a second provider is exactly the migration where it is likely.
/// </para>
/// </remarks>
internal sealed partial class PgMultiProviderGuard(
    IEnumerable<PgProviderLayout> layouts,
    IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dictionary<(string Database, string Schema, string Table), string> owners = [];

        foreach (PgProviderLayout layout in layouts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dataSource = PgDataSourceResolver.Resolve(services, layout.ProviderKey);
            var database = DatabaseIdentity(dataSource.GetConnectionString());
            var settings = services.GetRequiredKeyedService<PgOutboxSettings>(layout.ProviderKey);
            _ = OutboxRetirementGuard.Routes(services, layout.ProviderKey);
            var tables = settings.TableSettings;
            foreach (string name in TableNames(settings))
            {
                var key = (database, tables.DatabaseSchemaName, name);
                if (owners.TryGetValue(key, out string? other) && other != layout.ProviderKey)
                {
                    throw new InvalidOperationException(
                        $"PostgreSQL outbox providers '{other}' and '{layout.ProviderKey}' share table " +
                        $"'{tables.DatabaseSchemaName}.{name}'. Sharing tables can mix data or deliver every message twice. " +
                        "Give each provider its own schema or table names via WithOutboxSettings.");
                }

                owners[key] = layout.ProviderKey;
            }
        }

        return Task.CompletedTask;
    }

    private static IEnumerable<string> TableNames(PgOutboxSettings settings)
    {
        var tables = settings.TableSettings;
        yield return tables.TaskQueue.TableName;
        yield return tables.Message.TableName;
        yield return tables.Delivery.TableName;
        yield return tables.Error.TableName;
        yield return tables.Offset.TableName;
        yield return tables.Type.TableName;
        if (settings.Partitions.UseLost) yield return settings.Partitions.LostName(tables);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static string DatabaseIdentity(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        return $"Host={builder.Host?.ToUpperInvariant()};Port={builder.Port};Database={builder.Database}";
    }
}
