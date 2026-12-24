using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sa.Outbox.Delivery;
using Sa.Outbox.Partitional;
using Sa.Outbox.PostgreSql.Configuration;
using Sa.Outbox.PostgreSql.SqlBuilder;
using Sa.Partitional.PostgreSql;

namespace Sa.Outbox.PostgreSql.Partitional;

internal static class Setup
{
    private static ITableBuilder WithDefaultPartitionIf(this ITableBuilder b, bool enable) =>
        enable ? b.WithDefaultPartition() : b;

    private static IRangePartitionBuilder Apply(this IRangePartitionBuilder builder, PgOutboxPartition table,
        IPartitionCleanupGuard? guard = null)
    {
        table.Validate();
        if (table.Future is { } count) builder.PreCreate(count);
        if (table.Activity != null) builder.ForActiveBranches(table.Activity);
        if (table.Vacuum is { } v) builder.WithAutovacuum(v.Vacuum, v.Analyze);
        var policy = table.Policy;
        if (policy == null) return builder;
        if (guard != null) builder.GuardWith(guard);
        return policy.ArchiveSchema == null ? builder.DropAfter(policy.After) : builder.ArchiveAfter(policy.After).ToSchema(policy.ArchiveSchema);
    }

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
            var provider = sp.GetRequiredKeyedService<PgOutboxSettings>(scopeKey);
            var partitions = provider.Partitions;
            partitions.Validate();
            bool protectMessages = partitions.ProtectMessages;
            bool protectTasks = partitions.ProtectTasks;
            var routes = OutboxRetirementGuard.Routes(sp, scopeKey);
            bool HasUnknownGroup() => sp.GetService<IOutboxConsumerGroupCatalog>()?.GetGroupKeys()
                .Any(group => group.ProviderKey == scopeKey && !routes.Any(route => route.Group == group.GroupId)) == true;
            var messages = new OutboxRetirementGuard(tableSettings, routes, true, HasUnknownGroup);
            ProtectedRetirement? protection = protectMessages ? new(messages) : null;
            IPartitionCleanupGuard? tasks = protectTasks ? new OutboxRetirementGuard(tableSettings, routes, false, HasUnknownGroup) : null;
            if (protectMessages && partitions.TaskQueue.Policy != null)
                tasks = new PrimaryTaskRetention(tableSettings, messages, tasks);
            IPartitionManager Manager() => sp.GetRequiredKeyedService<IPartitionManager>(scopeKey);
            var clock = sp.GetService<TimeProvider>() ?? TimeProvider.System;
            IPartitionCleanupGuard? Track(bool enabled, bool source, IPartitionCleanupGuard? inner)
                => enabled ? new OutboxLossGuard(provider, clock, Manager, messages, source, inner) : inner;
            string support = messages.MigrationSql(partitions);
            builder.AddSchema(tableSettings.DatabaseSchemaName, schema =>
            {
                // Module cleanup visits tables in registration order. Keep Message before TaskQueue.
                ITableBuilder outboxTableBuilder = schema
                    .AddTable(tableSettings.Message.TableName, tableSettings.Message.Fields.All())
                    .PartitionByList(tableSettings.Message.Fields.TenantId, tableSettings.Message.Fields.MsgPart)
                    .ThenByRange(tableSettings.Message.Fields.MsgCreatedAt, partitions.Message.Period)
                    .Apply(partitions.Message, Track(partitions.Message.Losses, true, protection))
                    .WithFillFactor(partitions.Message.ResolveFillFactor(tableSettings.Message.FillFactor)) // insert only
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                    .AddPostSql(() => $"""
                        {sql.SqlCreateTypeTable}
                        {support}
                        {sql.SqlAddMsgSeqColumnToMsgTable}
                        {sql.SqlAddTraceIdColumnToMsgTable}
                        {sql.SqlCreateMsgCursorIndex}
                        """)
                ;

                ITableBuilder queueTableBuilder = schema
                    .AddTable(tableSettings.TaskQueue.TableName, tableSettings.TaskQueue.Fields.All())
                    .PartitionByList(tableSettings.TaskQueue.Fields.TenantId, tableSettings.TaskQueue.Fields.ConsumerGroup)
                    .ThenByRange(tableSettings.TaskQueue.Fields.TaskCreatedAt, partitions.TaskQueue.Period)
                    .Apply(partitions.TaskQueue, Track(partitions.TaskQueue.Losses, false, tasks))
                    .WithFillFactor(partitions.TaskQueue.ResolveFillFactor(tableSettings.TaskQueue.FillFactor))
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                    .AddPostSql(() => $"""
                        {sql.SqlCreateOffsetTable}
                        {sql.SqlAddMsgSeqColumnToTaskTable}
                        {sql.SqlAddGroupOffsetSeqColumnToOffsetTable}
                        {sql.SqlTranslateLegacyCursors}
                        {messages.RemoveGateSql}
                        {(tableSettings.TaskQueue.CreateRentIndex ? sql.SqlCreateTaskRentIndex : string.Empty)}
                        """)
                ;

                ITableBuilder deliveryTableBuilder = schema
                    .AddTable(tableSettings.Delivery.TableName, tableSettings.Delivery.Fields.All())
                    .PartitionByList(tableSettings.Delivery.Fields.TenantId, tableSettings.Delivery.Fields.ConsumerGroup)
                    .ThenByRange(tableSettings.Delivery.Fields.DeliveryCreatedAt, partitions.Delivery.Period)
                    .Apply(partitions.Delivery)
                    .WithFillFactor(partitions.Delivery.ResolveFillFactor(tableSettings.Delivery.FillFactor))
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                ;

                schema
                    .AddTable(tableSettings.Error.TableName, tableSettings.Error.Fields.All())
                    .PartitionByRange(tableSettings.Error.Fields.ErrorCreatedAt, partitions.Error.Period)
                    .Apply(partitions.Error)
                    .WithFillFactor(partitions.Error.ResolveFillFactor(tableSettings.Error.FillFactor))
                    .WithDefaultPartitionIf(tableSettings.UseDefaultPartition)
                ;


                AddLossTable(schema, partitions, tableSettings);
                outboxTableBuilder.WithBranches(ct => sp.GetRequiredKeyedService<MsgMigrationSupport>(scopeKey).GetPartsAsync(ct));
                queueTableBuilder.WithBranches(ct => sp.GetRequiredKeyedService<TaskMigrationSupport>(scopeKey).GetPartsAsync(ct));
                deliveryTableBuilder.WithBranches(ct => sp.GetRequiredKeyedService<TaskMigrationSupport>(scopeKey).GetPartsAsync(ct));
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
            opts.MaxPartitionsPerRun = settings.MaxPartitionsPerRun;
            opts.MaxBytesPerRun = settings.MaxBytesPerRun;
            opts.MaxRunDuration = settings.MaxRunDuration;
            opts.ExecutionInterval = settings.ExecutionInterval;
        }))
        ;

        return services;
    }

    private static void AddLossTable(ISchemaBuilder schema, PgOutboxPartitions partitions, PgOutboxTableSettings tableSettings)
    {
        if (!partitions.UseLost) return;
        string name = partitions.LostName(tableSettings);
        if (new[] { tableSettings.Message.TableName, tableSettings.TaskQueue.TableName, tableSettings.Delivery.TableName,
            tableSettings.Error.TableName, tableSettings.Type.TableName, tableSettings.Offset.TableName }.Contains(name, StringComparer.Ordinal))
        {
            throw new InvalidOperationException("The loss table must have its own name.");
        }
        schema.AddTable(name, OutboxLossGuard.Fields)
            .PartitionByRange("detected_at", partitions.Lost.Period)
            .Apply(partitions.Lost);
    }
}
