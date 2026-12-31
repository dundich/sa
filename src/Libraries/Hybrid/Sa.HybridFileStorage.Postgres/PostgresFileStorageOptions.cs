using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.Postgres;

/// <summary>Physical placement of PostgreSQL file contents. The logical key is always tenant and path.</summary>
public enum FilePartitionMode
{
    /// <summary>Keep metadata and contents together.</summary>
    TenantOnly,
    /// <summary>Store bytes by tenant and UTC month of the last content write.</summary>
    TenantByWriteTime,
    /// <summary>Store bytes by tenant and UTC expiry month, with a separate permanent leaf.</summary>
    TenantByExpiration,
    /// <summary>Shared catalog and independent metadata and content expiry tables.</summary>
    Indexed
}

/// <summary>
/// Configuration options for the PostgreSQL file storage provider.
/// </summary>
public sealed record PostgresFileStorageOptions
{
    /// <summary>Defaults to TenantOnly. A change to an existing table requires migration.</summary>
    public FilePartitionMode PartitionMode { get; set; }
    /// <summary>Indexed content lifetime. Defaults to ExpireDays.</summary>
    public FileRetention? DataRetention { get; set; }
    /// <summary>Indexed metadata lifetime. Defaults to content lifetime and cannot shorten it.</summary>
    public FileRetention? MetadataRetention { get; set; }
    /// <summary>Indexed payload partition granularity.</summary>
    public FilePartitionPeriod DataPartition { get; set; } = FilePartitionPeriod.Day;
    /// <summary>Indexed metadata partition granularity.</summary>
    public FilePartitionPeriod MetadataPartition { get; set; } = FilePartitionPeriod.Month;
    /// <summary>Retirement of completed Indexed data and metadata ranges. Defaults to transactional drop.</summary>
    public PartitionRetirementStrategy RetirementStrategy { get; set; }
    /// <summary>Wait after each concurrent detach before physical removal. Defaults to five seconds.</summary>
    public TimeSpan DropDelay { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Fixed HASH leaf count for the indexed catalog. Zero keeps a plain catalog.</summary>
    public int IndexPartitions { get; set; }

    internal bool Indexed => PartitionMode == FilePartitionMode.Indexed;
    internal bool Split => PartitionMode != FilePartitionMode.TenantOnly;

    /// <summary>
    /// Gets or sets the database schema name.
    /// When <c>null</c> (default), the schema is auto-detected from the connection's
    /// <c>Search Path</c> at startup, falling back to <c>"public"</c>.
    /// </summary>
    public string? SchemaName { get; set; }

    /// <summary>
    /// Gets or sets the database table name for storing file metadata.
    /// <b>Required</b>: every keyed registration owns its own table, so there is no default — an
    /// unset (empty) value fails validation. Must be a bare SQL identifier — quoting it
    /// (<c>"\"files\""</c>) is rejected rather than silently trimmed, because the same value is used
    /// for both the DDL and the queries.
    /// <para>
    /// The name is also the identity that keeps two registrations apart: two keyed storages may not
    /// declare the same <see cref="TableName"/> (they would run migration and cleanup over one
    /// physical table), and the collision is reported at startup.
    /// </para>
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the storage type identifier. Defaults to <c>"pg"</c>.
    /// </summary>
    public string StorageType { get; set; } = "pg";

    /// <summary>
    /// Gets or sets a value indicating whether this storage is read-only. Defaults to <c>false</c>.
    /// </summary>
    public bool IsReadOnly { get; set; }

    /// <summary>
    /// Gets or sets the basket (container) name. Defaults to <c>"share"</c>.
    /// </summary>
    public string Basket { get; set; } = StorageNaming.DefaultBasket;
    /// <summary>Lifetime in days from writing. Zero keeps files indefinitely.</summary>
    public int ExpireDays { get; set; }
    /// <summary>Create one LIST partition per tenant outside Indexed mode. Set before provisioning.</summary>
    public bool PartitionByTenant { get; set; } = true;
    /// <summary>Create an index for direct folder listings.</summary>
    public bool IndexFolders { get; set; } = true;
    /// <summary>Create an extension index for reporting queries.</summary>
    public bool IndexExtension { get; set; }
    /// <summary>Create an index for modification time filters.</summary>
    public bool IndexModifiedAt { get; set; } = true;
    /// <summary>Delay between cleanup runs. Null disables background deletion.</summary>
    public TimeSpan? CleanupInterval { get; set; }
    /// <summary>Maximum rows deleted per transaction.</summary>
    public int CleanupBatchSize { get; set; } = 1000;
    /// <summary>Maximum payload bytes per upload. Zero disables the application limit.</summary>
    public long MaxUploadSizeBytes { get; set; }

    /// <summary>Validates identifiers, limits and scheduling.</summary>
    public void Validate()
    {
        ValidateIdentifier(TableName, nameof(TableName));
        if (!Enum.IsDefined(PartitionMode)) throw new ArgumentOutOfRangeException(nameof(PartitionMode));
        ValidateLayout();
        if (!Indexed && Split && !PartitionByTenant) throw new ArgumentException("Monthly storage requires tenant partitions.");
        if (!Indexed && Split) ValidateIdentifier(TableName + "__data", nameof(TableName));
        StorageNaming.RequireStorageType(StorageType, nameof(StorageType));
        StorageNaming.ValidateBasket(Basket, nameof(Basket));

        if (SchemaName is not null)
        {
            // Only the first schema of a search_path list is the effective one for table resolution,
            // so a comma here would silently register the table under a name nothing can query.
            ValidateIdentifier(SchemaName, nameof(SchemaName));
        }

        ArgumentOutOfRangeException.ThrowIfNegative(ExpireDays);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(CleanupBatchSize);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxUploadSizeBytes);
        if (CleanupInterval is { } interval && (interval <= TimeSpan.Zero || interval.TotalMilliseconds > 4294967294))
            throw new ArgumentOutOfRangeException(nameof(CleanupInterval));
    }

    private void ValidateLayout()
    {
        if (!Enum.IsDefined(RetirementStrategy)) throw new ArgumentOutOfRangeException(nameof(RetirementStrategy));
        if (DropDelay < TimeSpan.Zero || DropDelay.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(DropDelay));
        if (!Indexed)
        {
            if (RetirementStrategy != PartitionRetirementStrategy.Drop)
                throw new ArgumentException("Concurrent range retirement requires Indexed mode.", nameof(RetirementStrategy));
            if (IndexPartitions != 0 || MetadataRetention != null || DataRetention != null)
                throw new ArgumentException("Independent retention and HASH require Indexed mode.");
            return;
        }
        if (!Enum.IsDefined(DataPartition)) throw new ArgumentOutOfRangeException(nameof(DataPartition));
        if (!Enum.IsDefined(MetadataPartition)) throw new ArgumentOutOfRangeException(nameof(MetadataPartition));
        ArgumentOutOfRangeException.ThrowIfNegative(IndexPartitions);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(IndexPartitions, 1024);
        ValidateIdentifier(TableName + "_data__y9999m12d31", nameof(TableName));
        DataRetention?.Validate();
        MetadataRetention?.Validate();
        if (DataRetention != null && ExpireDays != 0)
            throw new ArgumentException("Choose DataRetention or ExpireDays.");
    }

    private static void ValidateIdentifier(string name, string parameter)
    {
        StorageNaming.RequireIdentifier(name, parameter);
        if (System.Text.Encoding.UTF8.GetByteCount(name) > StorageNaming.IdentifierMaxLength)
            throw new ArgumentException("PostgreSQL identifiers must fit in 63 UTF-8 bytes.", parameter);
    }

    internal PostgresFileStorageOptions Copy() => this with
    {
        DataRetention = DataRetention is null ? null : DataRetention with { },
        MetadataRetention = MetadataRetention is null ? null : MetadataRetention with { }
    };

    internal void CopyTo(PostgresFileStorageOptions target)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.SchemaName = SchemaName;
        target.TableName = TableName;
        target.StorageType = StorageType;
        target.IsReadOnly = IsReadOnly;
        target.Basket = Basket;
        target.ExpireDays = ExpireDays;
        target.DataRetention = DataRetention is null ? null : DataRetention with { };
        target.MetadataRetention = MetadataRetention is null ? null : MetadataRetention with { };
        target.DataPartition = DataPartition;
        target.MetadataPartition = MetadataPartition;
        target.RetirementStrategy = RetirementStrategy;
        target.DropDelay = DropDelay;
        target.IndexPartitions = IndexPartitions;
        target.PartitionMode = PartitionMode;
        target.PartitionByTenant = PartitionByTenant;
        target.IndexFolders = IndexFolders;
        target.IndexExtension = IndexExtension;
        target.IndexModifiedAt = IndexModifiedAt;
        target.CleanupInterval = CleanupInterval;
        target.CleanupBatchSize = CleanupBatchSize;
        target.MaxUploadSizeBytes = MaxUploadSizeBytes;
    }
}
