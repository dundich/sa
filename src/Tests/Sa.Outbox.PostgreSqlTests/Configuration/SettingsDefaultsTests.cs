using Sa.Outbox.PostgreSql.Configuration;

namespace Sa.Outbox.PostgreSqlTests.Configuration;

/// <summary>
/// Freezes the real defaults of <see cref="PgOutboxCleanupSettings"/> so any
/// silent change of the property initializers is caught by the test.
/// </summary>
public class CleanupSettingsDefaultsTests
{
    [Fact]
    public void NewInstance_Defaults_AreAsDocumented()
    {
        var settings = new PgOutboxCleanupSettings();

        Assert.True(settings.AsBackgroundJob);
        Assert.Equal(TimeSpan.FromHours(4), settings.ExecutionInterval);
        Assert.Null(settings.MaxRunDuration);
        Assert.Null(settings.MaxBytesPerRun);
        Assert.Null(settings.MaxPartitionsPerRun);
    }
}

/// <summary>
/// Freezes the real defaults of <see cref="PgOutboxMigrationSettings"/> so any
/// silent change of the property initializers is caught by the test.
/// </summary>
public class MigrationSettingsDefaultsTests
{
    [Fact]
    public void NewInstance_Defaults_AreAsDocumented()
    {
        var settings = new PgOutboxMigrationSettings();

        Assert.True(settings.AsBackgroundJob);
        Assert.Equal(2, settings.ForwardDays);

        // 6 hours + jitter (1..58 min): total must fall inside [6h, 7h]
        Assert.True(settings.ExecutionInterval >= TimeSpan.FromHours(6),
            $"Expected >= 6h but got {settings.ExecutionInterval}");
        Assert.True(settings.ExecutionInterval < TimeSpan.FromHours(7),
            $"Expected < 7h but got {settings.ExecutionInterval}");
    }
}

/// <summary>
/// Freezes the real defaults of <see cref="PgOutboxTableSettings"/> —
/// in particular the new <c>UseDefaultPartition</c> flag that gates
/// <c>WithDefaultPartition()</c> on every outbox table.
/// </summary>
public class TableSettingsDefaultsTests
{
    [Fact]
    public void FillFactor_ReservesSpaceOnlyForTaskUpdates()
    {
        var settings = new PgOutboxTableSettings();

        Assert.Equal(40, settings.TaskQueue.FillFactor);
        Assert.Equal(100, settings.Message.FillFactor);
        Assert.Equal(100, settings.Delivery.FillFactor);
        Assert.Equal(100, settings.Error.FillFactor);
    }

    [Fact]
    public void NewInstance_Defaults_AreAsDocumented()
    {
        var settings = new PgOutboxTableSettings();

        Assert.Equal(PgOutboxTableSettings.Defaults.DatabaseSchemaName, settings.DatabaseSchemaName);
        Assert.Equal("public", settings.DatabaseSchemaName);

        // UseDefaultPartition must default to false — the previous behaviour
        // (no catch-all partitions) is preserved unless explicitly opted in.
        Assert.False(settings.UseDefaultPartition);

        // Sanity: the flag is settable
        settings.UseDefaultPartition = true;
        Assert.True(settings.UseDefaultPartition);
    }
}

/// <summary>
/// Freezes the real default of <see cref="PgOutboxBacklogSettings"/>: the gauges read the whole
/// lookback of each group unless a cap is configured, because a cap hides stale backlog.
/// </summary>
public class BacklogSettingsDefaultsTests
{
    [Fact]
    public void NewInstance_HasNoAgeLimit()
        => Assert.Null(new PgOutboxBacklogSettings().MaxTaskAge);

    [Fact]
    public void PositiveMaxTaskAge_PassesValidation()
    {
        var settings = new PgOutboxSettings();
        settings.BacklogSettings.MaxTaskAge = TimeSpan.FromHours(1);

        settings.Validate();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveMaxTaskAge_FailsValidationWithThePropertyName(int seconds)
    {
        var settings = new PgOutboxSettings();
        settings.BacklogSettings.MaxTaskAge = TimeSpan.FromSeconds(seconds);

        ArgumentException error = Assert.Throws<ArgumentException>(() => settings.Validate());

        Assert.Equal("MaxTaskAge", error.ParamName);
    }
}
