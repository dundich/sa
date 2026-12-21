using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Outbox.Partitional;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal static class Setup
{
    private static ITableBuilder WithDefaultPartitionIf(this ITableBuilder b, bool enable) =>
        enable ? b.WithDefaultPartition() : b;

    public static IServiceCollection AddOutboxPartitional(this IServiceCollection services, string scopeKey)
    {
        // Keyed by the provider: the support enumerates this provider's own tenants/parts.
        services.TryAddKeyedTransient<MsgMigrationSupport>(scopeKey, (sp, _) =>
            new MsgMigrationSupport(sp.GetKeyedService<IOutboxPartitionalSupport>(scopeKey)));
        services.TryAddKeyedTransient<TaskMigrationSupport>(scopeKey, (sp, _) =>
            new TaskMigrationSupport(sp.GetKeyedService<IOutboxPartitionalSupport>(scopeKey)));

        // Keyed module: the outbox tables, migration/cleanup settings and the migration/cleanup
        // jobs live in the outbox's own scope, never in the application's default partitional
        // module. The module falls back to the shared (unkeyed) outbox data source because it does
        // not pin a named one.
        _ = services.AddSaPartitional(scopeKey, (sp, builder) =>
        {
            SqlOutboxBuilder sql = sp.GetRequiredKeyedService<SqlOutboxBuilder>(scopeKey);
            var tableSettings = sql.TableSettings;

            builder.AddSchema(tableSettings.DatabaseSchemaName, schema =>
            {
                ITableBuilder outboxTableBuilder = schema
                    .AddTable(tableSettings.Message.TableName, tableSettings.Message.Fields.All())
                    .PartByList(tableSettings.Message.Fields.TenantId, tableSettings.Message.Fields.MsgPart)
                    .TimestampAs(tableSettings.Message.Fields.MsgCreatedAt)
                    .WithFillFactor(tableSettings.Message.FillFactor) // insert only
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                    .AddPostSql(() => $"""
                        {sql.SqlCreateTypeTable}
                        {sql.SqlAddMsgSeqColumnToMsgTable}
                        {sql.SqlAddTraceIdColumnToMsgTable}
                        {sql.SqlCreateMsgCursorIndex}
                        """)
                ;

                ITableBuilder queueTableBuilder = schema
                    .AddTable(tableSettings.TaskQueue.TableName, tableSettings.TaskQueue.Fields.All())
                    .PartByList(tableSettings.TaskQueue.Fields.TenantId, tableSettings.TaskQueue.Fields.ConsumerGroup)
                    .TimestampAs(tableSettings.TaskQueue.Fields.TaskCreatedAt)
                    .WithFillFactor(tableSettings.TaskQueue.FillFactor)
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                    .AddPostSql(() => $"""
                        {sql.SqlCreateOffsetTable}
                        {sql.SqlAddMsgSeqColumnToTaskTable}
                        {sql.SqlAddGroupOffsetSeqColumnToOffsetTable}
                        {sql.SqlTranslateLegacyCursors}
                        {(tableSettings.TaskQueue.CreateRentIndex ? sql.SqlCreateTaskRentIndex : string.Empty)}
                        """)
                ;

                ITableBuilder deliveryTableBuilder = schema
                    .AddTable(tableSettings.Delivery.TableName, tableSettings.Delivery.Fields.All())
                    .PartByList(tableSettings.Delivery.Fields.TenantId, tableSettings.Delivery.Fields.ConsumerGroup)
                    .TimestampAs(tableSettings.Delivery.Fields.DeliveryCreatedAt)
                    .WithFillFactor(tableSettings.Delivery.FillFactor)
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                ;

                ITableBuilder errorTableBuilder = schema
                    .AddTable(tableSettings.Error.TableName, tableSettings.Error.Fields.All())
                    .TimestampAs(tableSettings.Error.Fields.ErrorCreatedAt)
                    .WithFillFactor(tableSettings.Error.FillFactor)
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                ;


                outboxTableBuilder.AddMigration(sp.GetRequiredKeyedService<MsgMigrationSupport>(scopeKey));
                queueTableBuilder.AddMigration(sp.GetRequiredKeyedService<TaskMigrationSupport>(scopeKey));
                deliveryTableBuilder.AddMigration(sp.GetRequiredKeyedService<TaskMigrationSupport>(scopeKey));
                errorTableBuilder.AddMigration();
            })
            ;
        })
        .AddPartMigrationSchedule(b => b.Configure((sp, opts) =>
        {
            PgOutboxMigrationSettings settings = sp.GetRequiredKeyedService<PgOutboxMigrationSettings>(scopeKey);
            opts.AsBackgroundJob = settings.AsBackgroundJob;
            opts.ExecutionInterval = settings.ExecutionInterval;
            opts.ForwardDays = settings.ForwardDays;
        }))
        .AddPartCleanupSchedule(b => b.Configure((sp, opts) =>
        {
            PgOutboxCleanupSettings settings = sp.GetRequiredKeyedService<PgOutboxCleanupSettings>(scopeKey);
            opts.AsBackgroundJob = settings.AsBackgroundJob;
            opts.ExecutionInterval = settings.ExecutionInterval;
            opts.DropPartsAfterRetention = settings.DropPartsAfterRetention;
            opts.CleanupMode = settings.CleanupMode;
            opts.ArchiveSchemaName = settings.ArchiveSchemaName;
        }))
        ;

        return services;
    }
}
