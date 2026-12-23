namespace Sa.Outbox.PostgreSql.Configuration;

/// <summary>Represents the settings for configuring the Outbox tables in PostgreSQL.</summary>
/// <remarks>
/// <para>
/// Every name here is spliced into the generated SQL: the table and schema names go through
/// <see cref="PgOutboxTableSettingsExtensions.EscapeIdentifier"/>, while the <c>Fields.*</c> column
/// definitions are emitted <b>verbatim</b> as raw <c>name TYPE …</c> fragments that this module hands
/// to <c>Sa.Partitional.PostgreSql</c>. Column definitions are therefore trusted developer input;
/// <see cref="Validate"/> covers the table and schema names.
/// </para>
/// <para>
/// Configure the names <i>before</i> the container builds the Outbox services: <c>SqlOutboxBuilder</c>
/// (a singleton) composes all of its ~20 SQL templates from this instance in its constructor, so a
/// name changed afterwards would be seen by the readers (<c>NpgsqlOutboxReader</c> resolves column
/// ordinals by these names) but not by the generated SQL.
/// </para>
/// </remarks>
public sealed class PgOutboxTableSettings
{
    /// <summary>Contains default values for schema and table names.</summary>
    public static class Defaults
    {
        /// <summary>The default database schema name ("public").</summary>
        public const string DatabaseSchemaName = "public";

        /// <summary>The default base table name ("outbox"), from which all six table names derive.</summary>
        public const string DatabaseTableName = "outbox";

        /// <summary>
        /// Separator between the parts of a generated partition name. Must stay in step with
        /// <c>Sa.Partitional.PostgreSql</c>'s default — the Outbox registers its tables without
        /// <c>WithPartSeparator</c>, so this is what the names actually use. Pinned by
        /// <c>PgOutboxPartitionNameBudgetTests.Separator_MatchesThePartitionalDefault</c>.
        /// </summary>
        public const string SqlPartSeparator = "__";
    }

    /// <summary>Gets or sets the database schema name that owns all six outbox tables. Default is "public".</summary>
    public string DatabaseSchemaName { get; set; } = Defaults.DatabaseSchemaName;

    /// <summary>
    /// Whether to create a DEFAULT catch-all partition on every outbox table.
    /// When enabled, rows whose key was never migrated are kept instead of rejected.
    /// Default is false.
    /// </summary>
    public bool UseDefaultPartition { get; set; }

    /// <summary>The active task queue table (read-write, SKIP LOCKED). Table name equals the base table name.</summary>
    public TaskQueueTable TaskQueue { get; } = new();

    /// <summary>The source messages table (read-only, bulk BINARY COPY target).</summary>
    public MessageTable Message { get; } = new();

    /// <summary>The delivery history table (read-only).</summary>
    public DeliveryTable Delivery { get; } = new();

    /// <summary>The permanent errors table.</summary>
    public ErrorTable Error { get; } = new();

    /// <summary>The message-type registry table (type id ↔ name). No FillFactor property.</summary>
    public TypeTable Type { get; } = new();

    /// <summary>The consumer-group offsets table (advisory-locked). No FillFactor property.</summary>
    public OffsetTable Offset { get; } = new();

    /// <summary>
    /// Rejects table and schema names that cannot be spliced into the generated DDL safely, and
    /// consumer group ids whose partitions could never fit PostgreSQL's identifier limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Unlike <c>Sa.Partitional.PostgreSql</c>, this module does not quote the column names it
    /// generates DDL for: the <c>Fields</c> tables hand out raw <c>name TYPE …</c> fragments (they
    /// even carry <c>--</c> comments) and the builder pastes them into a comma-separated column list.
    /// Column definitions are therefore <b>trusted developer input</b> by design and cannot be
    /// pattern-checked — a definition legitimately contains semicolons and quotes.
    /// </para>
    /// <para>
    /// The bytes are checked here as well: a leaf name is
    /// <c>table{sep}tenant{sep}key{sep}dateSuffix</c>, and PostgreSQL truncates anything over 63. A name
    /// that long is otherwise only discovered when the DDL for that particular partition runs — for the
    /// delivery log, on the first <i>failed</i> delivery.
    /// </para>
    /// <para>
    /// Called once, when the settings are materialised from the container (see
    /// <c>PgOutboxConfiguration.RegisterOutboxSettings</c>), i.e. after every
    /// <c>WithOutboxSettings</c> action has run and before any SQL template is built.
    /// </para>
    /// </remarks>
    /// <param name="consumerGroupIds">
    /// The registered consumer groups, when the delivery side is part of the application (publish-only
    /// deployments have none). A group id is half of a task- and delivery-partition name, so a group
    /// that cannot fit is a configuration error that has to be reported now.
    /// </param>
    /// <exception cref="ArgumentException">A table, schema or consumer group name is unusable.</exception>
    internal void Validate(IReadOnlyCollection<string>? consumerGroupIds = null)
    {
        ValidateName(DatabaseSchemaName, nameof(DatabaseSchemaName));

        ValidateName(TaskQueue.TableName, nameof(TaskQueue.TableName));
        ValidateName(Message.TableName, nameof(Message.TableName));
        ValidateName(Delivery.TableName, nameof(Delivery.TableName));
        ValidateName(Error.TableName, nameof(Error.TableName));
        ValidateName(Type.TableName, nameof(Type.TableName));
        ValidateName(Offset.TableName, nameof(Offset.TableName));

        if (consumerGroupIds is null) return;

        foreach (string groupId in consumerGroupIds)
        {
            ValidateName(groupId, "Consumer group id");

            // The tenant id shares the same budget but is only known at runtime. Reserving its full
            // ten digits would reject group ids that work perfectly well with the one- or two-digit
            // tenants applications actually use, so a small allowance is reserved here and the exact
            // check (with the real tenant) runs in OutboxPartRepository before the DDL.
            TryEnsurePartitionFits(TaskQueue.TableName, groupId);
            TryEnsurePartitionFits(Delivery.TableName, groupId);
        }
    }

    /// <summary>Digits reserved for the tenant id by the startup check (see <see cref="Validate"/>).</summary>
    private const int ReservedTenantDigits = 3;

    /// <summary>
    /// Startup version of the partition-name budget check: reports the group id (not a per-table
    /// exception) when it leaves no room for the tenant. See <see cref="PgOutboxPartitionNames"/>.
    /// </summary>
    private static void TryEnsurePartitionFits(string tableName, string value)
    {
        int budget = PgOutboxPartitionNames.ValueBudget(tableName, 2) - ReservedTenantDigits;
        int actual = System.Text.Encoding.UTF8.GetByteCount(value);

        if (actual <= budget) return;

        throw new ArgumentException(
            $"Consumer group id '{value}' is {actual} bytes and does not fit in a partition of table "
            + $"'{tableName}': the name, its separators and the day suffix leave "
            + $"{PgOutboxPartitionNames.ValueBudget(tableName, 2)} bytes for the tenant id and the group, "
            + $"of which {ReservedTenantDigits} are reserved for the tenant. Shorten the group id or use a "
            + "shorter base table name with UseBaseTableName.");
    }

    private static void ValidateName(string? name, string what)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException($"{what} must not be null or blank.");

        if (name.IndexOfAny([';', '\n', '\r', '\0']) >= 0)
        {
            throw new ArgumentException(
                $"{what} '{name}' contains a character (';', a line break or NUL) that would break out "
                + "of the SQL it is spliced into.");
        }
    }

    /// <summary>Message table fields (append-only table, BINARY COPY target).</summary>
    public sealed class MessageTable
    {
        /// <summary>The table name suffix ("__msg$").</summary>
        public const string Suffix = "__msg$";

        /// <summary>Gets or sets the table name. Default is "{Defaults.DatabaseTableName}{Suffix}" (e.g. "outbox__msg$").</summary>
        public string TableName { get; set; } = $"{Defaults.DatabaseTableName}{Suffix}";

        /// <summary>Gets or sets the fill factor (10–100). PostgreSQL constraint — throws <see cref="ArgumentOutOfRangeException"/> outside this range.</summary>
        public int FillFactor
        {
            get => _fillFactor;
            set
            {
                if (value < 10 || value > 100)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), value,
                        "FillFactor must be between 10 and 100 (PostgreSQL constraint).");
                }

                _fillFactor = value;
            }
        }
        private int _fillFactor = 100;

        /// <summary>Gets the column definitions for the message table.</summary>
        public TableFields Fields { get; } = new();

        /// <summary>Column definitions for the message table.</summary>
        public sealed class TableFields
        {
            /// <summary>Message id — UUID v7, generated by the application. Partition sort key and join key.</summary>
            public string MsgId { get; set; } = OutboxFieldDefaults.MsgId;

            /// <summary>
            /// Database-assigned insertion order (BIGSERIAL). The consumption cursor lives on this
            /// column: after the C2 fix the cursor is no longer a v7 id minted by application clocks,
            /// so skewed clocks cannot make a message sort below an already-advanced cursor.
            /// </summary>
            public string MsgSeq { get; set; } = OutboxFieldDefaults.MsgSeq;

            /// <summary>Tenant id — first partitioning key.</summary>
            public string TenantId { get; set; } = OutboxFieldDefaults.TenantId;

            /// <summary>Message part — second partitioning key.</summary>
            public string MsgPart { get; set; } = OutboxFieldDefaults.MsgPart;

            /// <summary>Optional payload id supplied by the publisher.</summary>
            public string MsgPayloadId { get; set; } = OutboxFieldDefaults.MsgPayloadId;

            /// <summary>Per-message trace id: the caller-supplied value or the generated v7 UUID.</summary>
            public string MsgTraceId { get; set; } = OutboxFieldDefaults.MsgTraceId;

            /// <summary>Publishing span id, zero for legacy messages.</summary>
            public string MsgSpanId { get; set; } = OutboxFieldDefaults.MsgSpanId;

            /// <summary>Publishing span trace flags.</summary>
            public string MsgTraceFlags { get; set; } = OutboxFieldDefaults.MsgTraceFlags;

            /// <summary>Hash of the payload type (murmurHash3), matching the __type$ registry.</summary>
            public string MsgPayloadType { get; set; } = OutboxFieldDefaults.MsgPayloadType;

            /// <summary>Serialized message payload.</summary>
            public string MsgPayload { get; set; } = OutboxFieldDefaults.MsgPayload;

            /// <summary>Payload size in bytes.</summary>
            public string MsgPayloadSize { get; set; } = OutboxFieldDefaults.MsgPayloadSize;

            /// <summary>Creation time (ticks) — partition timestamp column.</summary>
            public string MsgCreatedAt { get; set; } = OutboxFieldDefaults.MsgCreatedAt;

            /// <summary>Returns the exact PostgreSQL column definitions used at table creation.</summary>
            public string[] All() =>
            [
                $"{MsgId} UUID NOT NULL, -- UUID v7 is gen by app",
                $"{MsgSeq} BIGSERIAL NOT NULL, -- insertion order, assigned by the DB; consumption cursor",
                $"{TenantId} INT NOT NULL DEFAULT 0",
                $"{MsgPart} TEXT NOT NULL",
                $"{MsgPayloadId} TEXT NOT NULL DEFAULT ''",
                $"{MsgTraceId} UUID NOT NULL DEFAULT '{Guid.Empty}', -- caller-supplied or generated trace id",
                $"{MsgSpanId} BIGINT NOT NULL DEFAULT 0",
                $"{MsgTraceFlags} SMALLINT NOT NULL DEFAULT 0",
                $"{MsgPayloadType} BIGINT NOT NULL DEFAULT 0",
                $"{MsgPayload} BYTEA NOT NULL",
                $"{MsgPayloadSize} INT NOT NULL DEFAULT 0",
                $"{MsgCreatedAt} BIGINT NOT NULL DEFAULT 0"
            ];
        }
    }

    /// <summary>Task queue table fields (read-write table, SKIP LOCKED).</summary>
    public sealed class TaskQueueTable
    {
        /// <summary>Gets or sets the table name. Default is <see cref="Defaults.DatabaseTableName"/> (e.g. "outbox").</summary>
        public string TableName { get; set; } = Defaults.DatabaseTableName;

        /// <summary>
        /// Whether the migration post-hook creates the partial rent index on the task table.
        /// Default is <see langword="false"/>; enable it for queues where retained terminal
        /// tasks make empty polls scan a large portion of the table. On an existing large table
        /// the blocking index creation should be scheduled in a maintenance window.
        /// </summary>
        public bool CreateRentIndex { get; set; }

        /// <summary>Gets or sets the fill factor (10–100). PostgreSQL constraint — throws <see cref="ArgumentOutOfRangeException"/> outside this range.</summary>
        public int FillFactor
        {
            get => _fillFactor;
            set
            {
                if (value < 10 || value > 100)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), value,
                        "FillFactor must be between 10 and 100 (PostgreSQL constraint).");
                }

                _fillFactor = value;
            }
        }
        private int _fillFactor = 65;

        /// <summary>Gets the column definitions for the task queue table.</summary>
        public TableFields Fields { get; } = new();

        /// <summary>Column definitions for the task queue table.</summary>
        public sealed class TableFields
        {
            /// <summary>Task surrogate id.</summary>
            public string TaskId { get; set; } = OutboxFieldDefaults.TaskId;

            /// <summary>Consumer group — second partitioning key.</summary>
            public string ConsumerGroup { get; set; } = OutboxFieldDefaults.ConsumerGroup;

            /// <summary>Lock TTL (ticks) — consumers competing with SKIP LOCKED skip rows whose lock is still valid.</summary>
            public string TaskLockExpiresOn { get; set; } = OutboxFieldDefaults.TaskLockExpiresOn;

            /// <summary>Transaction / correlation id of the worker processing the task.</summary>
            public string TaskTransactId { get; set; } = OutboxFieldDefaults.TaskTransactId;

            // Message references
            /// <summary>Reference to the source message (v7 UUID).</summary>
            public string MsgId { get; set; } = OutboxFieldDefaults.MsgId;

            /// <summary>
            /// Source message's database-assigned insertion order, denormalized alongside
            /// <see cref="MsgId"/> so <c>SqlLoadConsumerGroup</c> can <c>RETURNING msg_seq</c> and
            /// advance the cursor on the same column the <c>ORDER BY</c> used.
            /// </summary>
            public string MsgSeq { get; set; } = OutboxFieldDefaults.MsgSeq;

            /// <summary>Message part (denormalized).</summary>
            public string MsgPart { get; set; } = OutboxFieldDefaults.MsgPart;

            /// <summary>Tenant id — first partitioning key.</summary>
            public string TenantId { get; set; } = OutboxFieldDefaults.TenantId;

            /// <summary>Payload id (denormalized).</summary>
            public string MsgPayloadId { get; set; } = OutboxFieldDefaults.MsgPayloadId;

            /// <summary>Type hash (denormalized).</summary>
            public string MsgPayloadType { get; set; } = OutboxFieldDefaults.MsgPayloadType;

            /// <summary>Message creation time (denormalized).</summary>
            public string MsgCreatedAt { get; set; } = OutboxFieldDefaults.MsgCreatedAt;

            // Delivery information
            /// <summary>Id of the delivery record in __log$.</summary>
            public string DeliveryId { get; set; } = OutboxFieldDefaults.DeliveryId;

            /// <summary>Delivery attempt counter.</summary>
            public string DeliveryAttempt { get; set; } = OutboxFieldDefaults.DeliveryAttempt;

            /// <summary>Delivery status code; 0 = DeliveryStatusCode.Pending.</summary>
            public string DeliveryStatusCode { get; set; } = OutboxFieldDefaults.DeliveryStatusCode;

            /// <summary>Free-text status / error message.</summary>
            public string DeliveryStatusMessage { get; set; } = OutboxFieldDefaults.DeliveryStatusMessage;

            /// <summary>Time the delivery started (ticks).</summary>
            public string DeliveryCreatedAt { get; set; } = OutboxFieldDefaults.DeliveryCreatedAt;

            // Error reference
            /// <summary>Reference to the __error$ row for permanent failures.</summary>
            public string ErrorId { get; set; } = OutboxFieldDefaults.ErrorId;

            /// <summary>
            /// Task creation time — partition timestamp column. For a future-dated message the
            /// load anchors the task at the message's availability time
            /// (<c>max(load time, msg_created_at)</c>) so the task is not aged out or dropped
            /// before the batching window lets it become rentable.
            /// </summary>
            public string TaskCreatedAt { get; set; } = OutboxFieldDefaults.TaskCreatedAt;

            /// <summary>Returns the exact PostgreSQL column definitions used at table creation.</summary>
            public string[] All() =>
            [
                $"{TaskId} BIGSERIAL NOT NULL",
                $"{ConsumerGroup} TEXT NOT NULL",
                $"{TaskLockExpiresOn} BIGINT NOT NULL DEFAULT 0",
                $"{TaskTransactId} TEXT NOT NULL DEFAULT ''",
                $"{MsgId} UUID NOT NULL",
                $"{MsgSeq} BIGINT NOT NULL DEFAULT 0, -- denormalized, filled from the msg table",
                $"{MsgPart} TEXT NOT NULL",
                $"{TenantId} INT NOT NULL DEFAULT 0",
                $"{MsgPayloadId} TEXT NOT NULL DEFAULT ''",
                $"{MsgPayloadType} BIGINT NOT NULL DEFAULT 0",
                $"{MsgCreatedAt} BIGINT NOT NULL DEFAULT 0",
                $"{DeliveryId} BIGINT NOT NULL DEFAULT 0",
                $"{DeliveryAttempt} INT NOT NULL DEFAULT 0",
                $"{DeliveryStatusCode} INT NOT NULL DEFAULT {(int)Outbox.Delivery.DeliveryStatusCode.Pending}",
                $"{DeliveryStatusMessage} TEXT NOT NULL DEFAULT ''",
                $"{DeliveryCreatedAt} BIGINT NOT NULL DEFAULT 0",
                $"{ErrorId} BIGINT NOT NULL DEFAULT 0",
                $"{TaskCreatedAt} BIGINT NOT NULL DEFAULT 0"
            ];
        }
    }

    /// <summary>Delivery table fields (read-only table).</summary>
    public sealed class DeliveryTable
    {
        /// <summary>The table name suffix ("__log$").</summary>
        public const string Suffix = "__log$";

        /// <summary>Gets or sets the fill factor (10–100). PostgreSQL constraint — throws <see cref="ArgumentOutOfRangeException"/> outside this range.</summary>
        public int FillFactor
        {
            get => _fillFactor;
            set
            {
                if (value < 10 || value > 100)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), value,
                        "FillFactor must be between 10 and 100 (PostgreSQL constraint).");
                }

                _fillFactor = value;
            }
        }
        private int _fillFactor = 100;

        /// <summary>Gets or sets the table name. Default is "{Defaults.DatabaseTableName}{Suffix}" (e.g. "outbox__log$").</summary>
        public string TableName { get; set; } = $"{Defaults.DatabaseTableName}{Suffix}";

        /// <summary>Gets the column definitions for the delivery table.</summary>
        public TableFields Fields { get; } = new();

        /// <summary>Column definitions for the delivery table.</summary>
        public sealed class TableFields
        {
            /// <summary>Delivery record id.</summary>
            public string DeliveryId { get; set; } = OutboxFieldDefaults.DeliveryId;

            /// <summary>Final delivery status; 0 = Pending.</summary>
            public string DeliveryStatusCode { get; set; } = OutboxFieldDefaults.DeliveryStatusCode;

            /// <summary>Status / error message.</summary>
            public string DeliveryStatusMessage { get; set; } = OutboxFieldDefaults.DeliveryStatusMessage;

            /// <summary>Payload id.</summary>
            public string MsgPayloadId { get; set; } = OutboxFieldDefaults.MsgPayloadId;

            /// <summary>Tenant — first partitioning key.</summary>
            public string TenantId { get; set; } = OutboxFieldDefaults.TenantId;

            /// <summary>Consumer group — second partitioning key.</summary>
            public string ConsumerGroup { get; set; } = OutboxFieldDefaults.ConsumerGroup;

            /// <summary>Source task id.</summary>
            public string TaskId { get; set; } = OutboxFieldDefaults.TaskId;

            /// <summary>Task creation time.</summary>
            public string TaskCreatedAt { get; set; } = OutboxFieldDefaults.TaskCreatedAt;

            /// <summary>Worker transaction id.</summary>
            public string TaskTransactId { get; set; } = OutboxFieldDefaults.TaskTransactId;

            /// <summary>Lock TTL at delivery time.</summary>
            public string TaskLockExpiresOn { get; set; } = OutboxFieldDefaults.TaskLockExpiresOn;

            /// <summary>Reference to __error$ if the delivery ended in a permanent error.</summary>
            public string ErrorId { get; set; } = OutboxFieldDefaults.ErrorId;

            /// <summary>Delivery creation time — partition timestamp column.</summary>
            public string DeliveryCreatedAt { get; set; } = OutboxFieldDefaults.DeliveryCreatedAt;

            /// <summary>Returns the exact PostgreSQL column definitions used at table creation.</summary>
            public string[] All() =>
            [
                $"{DeliveryId} BIGSERIAL NOT NULL",
                $"{DeliveryStatusCode} INT NOT NULL DEFAULT {(int)Outbox.Delivery.DeliveryStatusCode.Pending}",
                $"{DeliveryStatusMessage} TEXT NOT NULL DEFAULT ''",
                $"{MsgPayloadId} TEXT NOT NULL DEFAULT ''",
                $"{TenantId} INT NOT NULL DEFAULT 0",
                $"{ConsumerGroup} TEXT NOT NULL",
                $"{TaskId} BIGINT NOT NULL DEFAULT 0",
                $"{TaskCreatedAt} BIGINT NOT NULL DEFAULT 0",
                $"{TaskTransactId} TEXT NOT NULL DEFAULT ''",
                $"{TaskLockExpiresOn} BIGINT NOT NULL DEFAULT 0",
                $"{ErrorId} BIGINT NOT NULL DEFAULT 0",
                $"{DeliveryCreatedAt} BIGINT NOT NULL DEFAULT 0"
            ];
        }
    }

    /// <summary>Error table fields (permanent errors, read-only).</summary>
    public sealed class ErrorTable
    {
        /// <summary>The table name suffix ("__error$").</summary>
        public const string Suffix = "__error$";

        /// <summary>Gets or sets the fill factor (10–100). PostgreSQL constraint — throws <see cref="ArgumentOutOfRangeException"/> outside this range.</summary>
        public int FillFactor
        {
            get => _fillFactor;
            set
            {
                if (value < 10 || value > 100)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value), value,
                        "FillFactor must be between 10 and 100 (PostgreSQL constraint).");
                }

                _fillFactor = value;
            }
        }
        private int _fillFactor = 100;

        /// <summary>Gets or sets the table name. Default is "{Defaults.DatabaseTableName}{Suffix}" (e.g. "outbox__error$").</summary>
        public string TableName { get; set; } = $"{Defaults.DatabaseTableName}{Suffix}";

        /// <summary>Gets the column definitions for the error table.</summary>
        public TableFields Fields { get; } = new();

        /// <summary>Column definitions for the error table.</summary>
        public sealed class TableFields
        {
            /// <summary>Error record id.</summary>
            public string ErrorId { get; set; } = OutboxFieldDefaults.ErrorId;

            /// <summary>Error type name.</summary>
            public string ErrorType { get; set; } = OutboxFieldDefaults.ErrorType;

            /// <summary>Error message.</summary>
            public string ErrorMessage { get; set; } = OutboxFieldDefaults.ErrorMessage;

            /// <summary>Creation time — partition timestamp column.</summary>
            public string ErrorCreatedAt { get; set; } = OutboxFieldDefaults.ErrorCreatedAt;

            /// <summary>Returns the exact PostgreSQL column definitions used at table creation.</summary>
            public string[] All() =>
            [
                $"{ErrorId} BIGINT NOT NULL",
                $"{ErrorType} TEXT NOT NULL",
                $"{ErrorMessage} TEXT NOT NULL DEFAULT ''",
                $"{ErrorCreatedAt} BIGINT NOT NULL DEFAULT 0"
            ];
        }
    }

    /// <summary>Type table fields (message-type registry, type id ↔ name).</summary>
    public sealed class TypeTable
    {
        /// <summary>The table name suffix ("__type$").</summary>
        public const string Suffix = "__type$";

        /// <summary>Gets or sets the table name. Default is "{Defaults.DatabaseTableName}{Suffix}" (e.g. "outbox__type$").</summary>
        public string TableName { get; set; } = $"{Defaults.DatabaseTableName}{Suffix}";

        /// <summary>Gets the column definitions for the type table.</summary>
        public TableFields Fields { get; } = new();

        /// <summary>Column definitions for the type table.</summary>
        public sealed class TableFields
        {
            /// <summary>Type hash (murmurHash3) — primary key.</summary>
            public string TypeId { get; set; } = OutboxFieldDefaults.TypeId;

            /// <summary>Full type name.</summary>
            public string TypeName { get; set; } = OutboxFieldDefaults.TypeName;

            /// <summary>Returns the exact PostgreSQL column definitions used at table creation.</summary>
            public string[] All() =>
            [
                $"{TypeId} BIGINT NOT NULL",
                $"{TypeName} TEXT NOT NULL"
            ];
        }
    }

    /// <summary>Offset table fields (consumer-group offsets, advisory-locked).</summary>
    public sealed class OffsetTable
    {
        /// <summary>The table name suffix ("__offset$").</summary>
        public const string Suffix = "__offset$";

        /// <summary>Gets or sets the table name. Default is "{Defaults.DatabaseTableName}{Suffix}" (e.g. "outbox__offset$").</summary>
        public string TableName { get; set; } = $"{Defaults.DatabaseTableName}{Suffix}";

        /// <summary>Gets the column definitions for the offset table.</summary>
        public TableFields Fields { get; } = new();

        /// <summary>Column definitions for the offset table.</summary>
        public sealed class TableFields
        {
            /// <summary>Consumer group id — part of the primary key.</summary>
            public string ConsumerGroup { get; set; } = OutboxFieldDefaults.ConsumerGroup;

            /// <summary>Tenant — part of the primary key.</summary>
            public string TenantId { get; set; } = OutboxFieldDefaults.TenantId;

            /// <summary>Legacy cursor column — UUID v7, kept for rolling upgrades and removed by a later contract version.</summary>
            public string GroupOffset { get; set; } = OutboxFieldDefaults.GroupOffset;

            /// <summary>Live cursor column — a <c>msg_seq</c> (BIGINT, database-assigned insertion order). Used by the loader since the C2 fix.</summary>
            public string GroupOffsetSeq { get; set; } = OutboxFieldDefaults.GroupOffsetSeq;

            /// <summary>Last offset update time.</summary>
            public string GroupUpdatedAt { get; set; } = OutboxFieldDefaults.GroupUpdatedAt;

            /// <summary>Returns the exact PostgreSQL column definitions used at table creation.</summary>
            public string[] All() =>
            [
                $"{ConsumerGroup} TEXT",
                $"{TenantId} INT NOT NULL DEFAULT 0",
                $"{GroupOffset} UUID NOT NULL DEFAULT '{Guid.Empty}', -- legacy, dropped by a later version",
                $"{GroupOffsetSeq} BIGINT NOT NULL DEFAULT 0", // live cursor
                $"{GroupUpdatedAt} TIMESTAMP WITH TIME ZONE DEFAULT NOW()"
            ];
        }
    }
}
