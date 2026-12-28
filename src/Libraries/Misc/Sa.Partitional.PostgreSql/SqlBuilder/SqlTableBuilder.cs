namespace Sa.Partitional.PostgreSql.SqlBuilder;

internal sealed class SqlTableBuilder(ITableSettings settings) : ISqlTableBuilder
{
    private readonly SqlRootBuilder rootBuilder = new(settings);
    private readonly Lazy<string>? hashLeaves = settings.Layout.RootHash ? new(() => settings.CreateHashLeaves(null, [])) : null;
    private readonly SqlPartListBuilder partListBuilder = new(settings);
    private readonly SqlPartRangeBuilder partRangeBuilder = new(settings);

    public string FullName => settings.FullName;

    public ITableSettings Settings => settings;
    public PartitionRetention? Retention => settings.Retention;

    public PgPartBy? PartBy => settings.Layout.Range?.Period;


    public string CreateSql(DateTimeOffset? date, params StrOrNum[] partValues)
        => Compose(date, partValues, includeRoot: true);

    public string CreatePartSql(DateTimeOffset? date, StrOrNum[] partValues)
        => Compose(date, partValues, includeRoot: false);

    private string Compose(DateTimeOffset? date, StrOrNum[] partValues, bool includeRoot)
    {
        ArgumentNullException.ThrowIfNull(partValues);
        if (date.HasValue != (PartBy != null)) throw new InvalidOperationException($"Date does not match layout for {FullName}.");

        // The number of list levels is fixed by the configuration, so a different number of values
        // is a caller bug, not a variant of the DDL. This used to be tolerated under an
        // "-- incomplete number of parts" comment: the result was a partition tree whose deepest
        // level had no range leaf, so every INSERT for that date then failed with "no partition of
        // relation ... found for row" - although the call that produced the DDL reported success.
        if (settings.Layout.ListColumns.Count != partValues.Length)
        {
            throw new ArgumentException(
                $"Table '{settings.FullName}' has {settings.Layout.ListColumns.Count} list partition "
                + $"field(s){Describe(settings.Layout.ListColumns)}, so exactly that many partition "
                + $"values are required, but {partValues.Length} were given.",
                nameof(partValues));
        }

        // "O" (round-trip) keeps the annotating comment culture-independent, so the generated SQL
        // is byte-identical on every machine.
        //
        // An adopted table already exists as a plain table and is converted to a partitioned root by
        // the adoption step; emitting CREATE TABLE IF NOT EXISTS here would silently no-op against a
        // table the library does not own (or, worse, create an empty root when the real one is
        // missing). The root DDL is therefore reserved for Create mode and for the conversion itself
        // (see CreateRootSql).
        //
        string rootSql = includeRoot ? RootSql() : string.Empty;

        return
$"""
-- {date:O}
{rootSql}
{(hashLeaves?.Value ?? partListBuilder.CreateSql(partValues))}
{(date is { } time ? partRangeBuilder.CreateSql(time, partValues) : string.Empty)}
{(settings.Layout.NestedHash ? settings.CreateHashLeaves(date, partValues) : string.Empty)}
""";
    }

    public string CreateRootSql() => rootBuilder.CreateSql();


    private string RootSql()
        => settings.RootMode == TableRootMode.Adopt
            ? PartitionCatalog.Create(settings, [], null, "RAISE EXCEPTION 'Missing adopted root';")
            : rootBuilder.CreateSql();

    private static string Describe(IReadOnlyList<string> fieldNames)
        => fieldNames.Count == 0 ? " (the table is range-partitioned only)" : $" ({string.Join(", ", fieldNames)})";

    public override string ToString() => $"{FullName} {Settings.Layout.ListColumns}";

    public string SelectPartsFromDate { get; } = settings.SelectPartsFromDateSql();

    public string SelectPartsToDate { get; } = settings.SelectPartsToDateSql();
}
