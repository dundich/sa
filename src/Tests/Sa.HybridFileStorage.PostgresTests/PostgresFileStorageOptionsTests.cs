using Sa.HybridFileStorage.Postgres;
using Sa.Partitional.PostgreSql;

namespace Sa.HybridFileStorage.PostgresTests;

/// <summary>
/// These options used to reach the DDL completely unvalidated. A malformed <c>TableName</c> or
/// <c>StorageType</c> only surfaced as <c>relation does not exist</c> on the first upload, and a
/// <c>StorageType</c> needing sanitisation produced file IDs the storage could not parse back.
/// </summary>
public sealed class PostgresFileStorageOptionsTests
{
    private static PostgresFileStorageOptions ValidOptions() => new() { TableName = "files" };

    [Fact]
    public void RetirementIsOptInAndCopiedWithoutChangingTheLayout()
    {
        var settings = ValidOptions() with { PartitionMode = FilePartitionMode.Indexed };
        Assert.Equal(PartitionRetirementStrategy.Drop, settings.RetirementStrategy);
        Assert.Equal(TimeSpan.FromSeconds(5), settings.DropDelay);
        var original = IndexedLayout.Identity(settings);
        settings.RetirementStrategy = PartitionRetirementStrategy.DetachConcurrently;
        settings.DropDelay = TimeSpan.Zero;
        var copy = new PostgresFileStorageOptions();
        settings.Copy().CopyTo(copy);
        copy.Validate();
        Assert.Equal(settings, copy);
        Assert.Equal(original, IndexedLayout.Identity(copy));
        Assert.Throws<ArgumentException>(() => (copy with { PartitionMode = FilePartitionMode.TenantOnly }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (copy with { RetirementStrategy = (PartitionRetirementStrategy)42 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (copy with { DropDelay = TimeSpan.FromTicks(-1) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (copy with { DropDelay = TimeSpan.MaxValue }).Validate());
    }

    [Fact]
    public void Validate_Accepts_Defaults()
    {
        ValidOptions().Validate();
    }

    [Fact]
    public void Validate_Rejects_DefaultOptions_BecauseTableNameIsRequired()
    {
        var ex = Assert.Throws<ArgumentException>(() => new PostgresFileStorageOptions().Validate());
        Assert.Equal(nameof(PostgresFileStorageOptions.TableName), ex.ParamName);
    }

    // ---------- TableName ----------

    [Theory]
    [InlineData("files")]
    [InlineData("binary_data")]
    [InlineData("_files")]
    [InlineData("Files2025")]
    public void Validate_Accepts_GoodTableName(string tableName)
    {
        var options = ValidOptions();
        options.TableName = tableName ?? TestValue.Null<string>();

        options.Validate();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_Rejects_EmptyTableName(string? tableName)
    {
        var options = ValidOptions();
        options.TableName = tableName ?? TestValue.Null<string>();

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.TableName), ex.ParamName);
    }

    [Theory]
    [InlineData("\"files\"")]     // was silently Trim('"')-ed, masking the typo
    [InlineData("my files")]
    [InlineData("files;DROP TABLE x")]
    [InlineData("1files")]
    public void Validate_Rejects_MalformedTableName(string tableName)
    {
        var options = ValidOptions();
        options.TableName = tableName ?? TestValue.Null<string>();

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.TableName), ex.ParamName);
    }

    [Fact]
    public void Validate_Rejects_TooLongTableName()
    {
        var options = ValidOptions();
        options.TableName = new string('a', 64);

        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    [Fact]
    public void Validate_Accepts_A63CharacterTableName()
    {
        var options = ValidOptions();
        options.TableName = "a" + new string('b', 62);

        options.Validate();
    }

    // ---------- StorageType ----------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("pg:1")]         // a colon is found before the "://" scheme separator
    [InlineData("pg/1")]
    public void Validate_Rejects_StorageTypeThatWouldBreakFileIds(string? storageType)
    {
        var options = ValidOptions();
        options.StorageType = storageType ?? TestValue.Null<string>();

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.StorageType), ex.ParamName);
    }

    [Fact]
    public void Validate_Rejects_TooLongStorageType()
    {
        var options = ValidOptions();
        options.StorageType = new string('a', 11);

        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    // ---------- Basket ----------

    [Theory]
    [InlineData("ab")]
    [InlineData("1share")]
    [InlineData("a/b")]
    public void Validate_Rejects_MalformedBasket(string basket)
    {
        var options = ValidOptions();
        options.Basket = basket;

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.Basket), ex.ParamName);
    }

    // ---------- SchemaName ----------

    [Fact]
    public void Validate_Allows_NullSchemaName_SoItCanBeAutoDetected()
    {
        var options = ValidOptions();
        options.SchemaName = null;

        options.Validate();
    }

    [Fact]
    public void Validate_Rejects_SchemaNameList()
    {
        // The auto-detection splits search_path on ',' and takes element 0, so an explicit
        // comma-separated value would register the table where nothing can query it.
        var options = ValidOptions();
        options.SchemaName = "storage,public";

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.SchemaName), ex.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("1storage")]
    [InlineData("storage.public")]
    [InlineData("storage; DROP SCHEMA x")]
    public void Validate_Rejects_MalformedSchemaName(string schemaName)
    {
        var options = ValidOptions();
        options.SchemaName = schemaName;

        Assert.Throws<ArgumentException>(() => options.Validate());
    }

    // ---------- numeric options ----------

    [Theory]
    [InlineData(-1)]
    public void Validate_Rejects_NegativeExpireDays(int days)
    {
        var options = ValidOptions();
        options.ExpireDays = days;

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.ExpireDays), ex.ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Validate_Rejects_NonPositiveCleanupBatchSize(int days)
    {
        var options = ValidOptions();
        options.CleanupBatchSize = days;

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.CleanupBatchSize), ex.ParamName);
    }

    [Fact]
    public void Validate_Rejects_NegativeMaxUploadSizeBytes()
    {
        var options = ValidOptions();
        options.MaxUploadSizeBytes = -1;

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.MaxUploadSizeBytes), ex.ParamName);
    }

    [Fact]
    public void Validate_Accepts_ZeroMaxUploadSizeBytes_AsNoLimit()
    {
        var options = ValidOptions();
        options.MaxUploadSizeBytes = 0;

        options.Validate();
    }

    [Fact]
    public void RejectsZeroCleanupInterval()
    {
        var options = ValidOptions();
        options.CleanupInterval = TimeSpan.Zero;
        Assert.Throws<ArgumentOutOfRangeException>(options.Validate);
    }

    [Fact]
    public void Validate_ReportsTheFirstOffendingProperty()
    {
        var options = new PostgresFileStorageOptions
        {
            TableName = "\"files\"",
            StorageType = string.Empty,
            Basket = "ab",
        };

        var ex = Assert.ThrowsAny<ArgumentException>(() => options.Validate());
        Assert.Equal(nameof(options.TableName), ex.ParamName);
    }

    [Fact]
    public void Defaults_AreTheDocumentedOnes()
    {
        var options = new PostgresFileStorageOptions();

        Assert.Null(options.SchemaName);
        Assert.Equal(string.Empty, options.TableName);
        Assert.Equal("pg", options.StorageType);
        Assert.Equal(Sa.HybridFileStorage.StorageNaming.DefaultBasket, options.Basket);
        Assert.False(options.IsReadOnly);
        Assert.Equal(0, options.ExpireDays);
        Assert.Equal(1000, options.CleanupBatchSize);
        Assert.True(options.PartitionByTenant);
        Assert.Equal(0, options.MaxUploadSizeBytes);
    }

    [Fact]
    public void Copy_CopiesEveryProperty()
    {
        // A property added to the options without a line in CopyTo would be silently dropped for
        // the explicit-instance overloads, which seed the pipeline through it. Record equality
        // compares every property, so this fails as soon as the two lists drift apart.
        var source = new PostgresFileStorageOptions
        {
            SchemaName = "storage",
            TableName = "files",
            StorageType = "pgc",
            IsReadOnly = true,
            Basket = "archive",
            ExpireDays = 7,
            CleanupBatchSize = 3,
            PartitionByTenant = false,
            MaxUploadSizeBytes = 1024,
        };

        PostgresFileStorageOptions copy = source.Copy();

        Assert.NotSame(source, copy);
        Assert.Equal(source, copy);

        var target = new PostgresFileStorageOptions();
        source.CopyTo(target);

        Assert.Equal(source, target);
    }
}
