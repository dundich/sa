using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Partitional.ConsoleApp;
using Sa.Partitional.PostgreSql;


Console.WriteLine("Hello, Partitional.PostgreSql!");

var connectionString = "Host=localhost;Username=postgres;Password=postgres;Database=postgres";


var hostBuilder = Host.CreateApplicationBuilder(args);

hostBuilder.Services
    .AddSingleton<Tester>()
    .AddLogging(c => c.AddConsole())
    .AddSaPartitional(pg => pg
        .WithConnectionString(connectionString)
        .WithMigration(m =>
        {
            m.AsBackgroundJob = true;
            m.ExecutionInterval = TimeSpan.FromHours(2);
            m.ForwardDays = 2;
        })
        .WithCleanup(c =>
        {
            c.AsBackgroundJob = true;
        })
        .WithTables((_, tables) => tables.AddSchema("public", schema =>
        {
            schema.AddTable("readings", "id bigint", "device_id int", "day date")
                .PartitionByDay("day").DropAfter(TimeSpan.FromDays(30))
                .ThenByHash(4, "device_id");

            schema.AddTable("catalog", "tenant_id int", "path text")
                .PartitionByList("tenant_id")
                .ThenByHash(4, "path").WithBranches([42], [57]);

            schema.AddTable("events", "id bigint", "tenant_id int", "day date")
                .PartitionByList("tenant_id").ThenByRange("day", PgPartBy.Day)
                .PreCreate(1).DropAfter(TimeSpan.FromDays(7))
                .ThenByHash(4, "id").WithBranches([42], [57]);

            // Configure the 'customer' table
            schema.AddTable("customer",
                "id INT NOT NULL",
                "country TEXT NOT NULL",
                "city TEXT NOT NULL"
            )
            // Separate partitions in tables
            .WithPartSeparator("_")
            // Partition by 'country' and 'city' then by UTC day
            .PartitionByList("country", "city").ThenByRange("created_at", PgPartBy.Day)
            .DropAfter(TimeSpan.FromDays(21))
            // Migration of partitions for each tenant by city
            .WithChildren("RU", "Moscow", "Samara")
            .WithChildren("USA", "Alabama", "New York")
            .WithChildren("FR", "Paris", "Lyon", "Bordeaux");
        })));


using IHost host = hostBuilder.Build();


await host.Services.GetRequiredService<Tester>()
    .ShouldRunTest(host.Services.GetRequiredService<IPartitionManager>());

await Task.Delay(2000);

namespace Partitional.ConsoleApp
{
    public sealed class Tester(ILogger<Tester> logger, IPartRepository repository)
    {
        public async Task ShouldRunTest(IPartitionManager partition)
        {
            await partition.MigrateAsync();
            var parts = await repository.GetPartsToDateAsync("customer", DateTime.Now.AddDays(3));

            if (logger.IsEnabled(LogLevel.Information))
            {
#pragma warning disable CA1873 // The list is built only when the level is enabled.
                SampleLog.PartsListed(logger, string.Join(Environment.NewLine, parts.Select(c => c.Id)));
#pragma warning restore CA1873
            }
            SampleLog.PartsLoaded(logger, parts.Count > 0);
        }
    }
}

internal static partial class SampleLog
{
    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "list of parts:\n{Parts}")]
    public static partial void PartsListed(ILogger logger, string parts);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Successfully: {Ok}")]
    public static partial void PartsLoaded(ILogger logger, bool ok);
}
