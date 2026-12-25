using Sa.Classes;
using Sa.Extensions;
using System.Text.RegularExpressions;

namespace Sa.Partitional.PostgreSql;

/// <summary>
/// Encapsulates a PostgreSQL partitioning strategy (day / month / year) together with the functions
/// needed to compute date ranges, format partition names, and parse them back.
/// </summary>
public sealed record PgPartBy : Enumeration<PgPartBy>
{
    /// <summary>The underlying <see cref="PartByRange"/> enum value.</summary>
    public required PartByRange PartByRange { get; init; }

    /// <summary>Computes the inclusive-exclusive <see cref="LimSection{T}"/> for a given date.</summary>
    public required Func<DateTimeOffset, LimSection<DateTimeOffset>> GetRange { get; init; }

    /// <summary>Formats a <see cref="DateTimeOffset"/> into a PostgreSQL-compatible partition name.</summary>
    public required Func<DateTimeOffset, string> Fmt { get; init; }

    /// <summary>Parses a partition name string back into a <see cref="DateTimeOffset"/>.</summary>
    public required Func<string, DateTimeOffset?> ParseFmt { get; init; }

    /// <summary>
    /// Day-based partitioning (<c>yYYYYmmDD</c>).
    /// </summary>
    public static readonly PgPartBy Day = new()
    {
        Id = (int)PartByRange.Day,
        Name = PartByRange.Day.ToString(),
        PartByRange = PartByRange.Day,
        GetRange = static date => date.ToUniversalTime().StartOfDay().RangeTo(date => date.AddDays(1), false),
        Fmt = static ts => UtcStamp(ts, static u => $"y{u.Year:0000}m{u.Month:00}d{u.Day:00}"),
        ParseFmt = static str => StrToDate(str, PartByRange.Day),
    };

    /// <summary>
    /// Month-based partitioning (<c>yYYYYmm</c>).
    /// </summary>
    public static readonly PgPartBy Month = new()
    {
        Id = (int)PartByRange.Month,
        Name = PartByRange.Month.ToString(),
        PartByRange = PartByRange.Month,
        GetRange = static date => date.ToUniversalTime().StartOfMonth().RangeTo(date => date.AddMonths(1), false),
        Fmt = static ts => UtcStamp(ts, static u => $"y{u.Year:0000}m{u.Month:00}"),
        ParseFmt = static str => StrToDate(str, PartByRange.Month),
    };

    /// <summary>
    /// Year-based partitioning (<c>yYYYY</c>).
    /// </summary>
    public static readonly PgPartBy Year = new()
    {
        Id = (int)PartByRange.Year,
        Name = PartByRange.Year.ToString(),
        PartByRange = PartByRange.Year,
        GetRange = static date => date.ToUniversalTime().StartOfYear().RangeTo(date => date.AddYears(1), false),
        Fmt = static ts => UtcStamp(ts, static u => $"y{u.Year:0000}"),
        ParseFmt = static str => StrToDate(str, PartByRange.Year),
    };

    /// <summary>
    /// Renders the partition name from a date's <b>UTC</b> calendar parts, matching the UTC range
    /// produced by <c>GetRange</c>. Using the caller's local parts here would name the partition
    /// after one day while bounding it by another, and two hosts in different time zones could then
    /// create two partitions for the same instant.
    /// </summary>
    private static string UtcStamp(DateTimeOffset date, Func<DateTimeOffset, string> format) => format(date.ToUniversalTime());



    #region methods

    /// <summary>
    /// Resolves a <see cref="PgPartBy"/> instance from a <see cref="PartByRange"/> enum value.
    /// Falls back to <see cref="Day"/> when the range is not found.
    /// </summary>
    /// <param name="range">The partitioning range to look up.</param>
    /// <returns>The matching <see cref="PgPartBy"/>, or <see cref="Day"/> as default.</returns>
    public static PgPartBy FromRange(PartByRange range)
        => Enumeration.GetAll<PgPartBy>().FirstOrDefault(c => c.PartByRange == range) ?? Day;

    /// <summary>
    /// Resolves a <see cref="PgPartBy"/> instance from the value stored in the partition cache's
    /// <c>part_by</c> column, i.e. from <c>Name</c> (<c>"Day"</c>, <c>"Month"</c>, <c>"Year"</c>).
    /// </summary>
    /// <param name="part">The stored strategy name; <c>null</c> or an unknown name falls back to <see cref="Day"/>.</param>
    /// <returns>The corresponding <see cref="PgPartBy"/>.</returns>
    /// <remarks>
    /// The lookup is by <c>Name</c> because that is what <c>SqlTemplate</c> writes into
    /// <c>part_by</c>. It used to go through <c>Part.TryFromName</c>, whose registry holds
    /// the single entry <c>"root"</c>: every stored value therefore missed and resolved to
    /// <see cref="Part.Root"/>, i.e. to <see cref="Day"/>. A month- or year-partitioned table was
    /// then checked against a one-day range by <c>PartCache.InCache</c>, which never matched and
    /// re-ran the partition DDL on every call.
    /// </remarks>
    public static PgPartBy FromPartName(string? part)
        => Enumeration.GetAll<PgPartBy>().FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.Ordinal)) ?? Day;

    /// <summary>
    /// Returns the human-readable name of this partitioning strategy.
    /// </summary>
    public override string ToString() => Name;


    private static DateTimeOffset? StrToDate(string str, PartByRange range)
    {
        if (string.IsNullOrWhiteSpace(str)) return null;

        ReadOnlySpan<char> span = str.AsSpan();

        // Zero is outside the valid range for every date component.
        static int Component(ReadOnlySpan<char> digits) =>
            int.TryParse(digits, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;

        // The regexes validate the *shape* (a day/month/year suffix of the right digit count), not
        // that the numbers are a real calendar value: "y2026m13d45" matches and then makes the
        // DateTimeOffset constructor throw. The nullable return type promises "not parseable" for
        // exactly that case, and a caller reading a cached or legacy name must not be taken down by
        // one bad row, so the range check is an ordinary miss instead of an exception.
        try
        {
            return range switch
            {
                PartByRange.Day => FmtRegex.GetDayRegEx().IsMatch(span) ? new DateTimeOffset(Component(span[^10..^6]), Component(span[^5..^3]), Component(span[^2..]), 0, 0, 0, TimeSpan.Zero) : null,
                PartByRange.Month => FmtRegex.GetMonthRegEx().IsMatch(span) ? new DateTimeOffset(Component(span[^7..^3]), Component(span[^2..]), 1, 0, 0, 0, TimeSpan.Zero) : null,
                PartByRange.Year => FmtRegex.GetYearRegEx().IsMatch(span) ? new DateTimeOffset(Component(span[^4..]), 1, 1, 0, 0, 0, TimeSpan.Zero) : null,
                _ => null,
            };
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    #endregion
}


static partial class FmtRegex
{
    [GeneratedRegex(@".*y(\d{4})m(\d{2})d(\d{2})$")]
    public static partial Regex GetDayRegEx();

    [GeneratedRegex(@".*y(\d{4})m(\d{2})$")]
    public static partial Regex GetMonthRegEx();

    [GeneratedRegex(@".*y(\d{4})$")]
    public static partial Regex GetYearRegEx();
}
