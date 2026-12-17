using Sa.Schedule.Cron;
using System.Globalization;

namespace Sa.ScheduleTests;

public class CronTimingTests
{
    [Theory]
    [InlineData("* * * * *", "2026-06-25T10:30:00Z", "2026-06-25T10:31:00Z")]
    [InlineData("0 9 * * *", "2026-06-25T08:00:00Z", "2026-06-25T09:00:00Z")]
    [InlineData("0 9 * * *", "2026-06-25T09:00:00Z", "2026-06-26T09:00:00Z")]
    [InlineData("0 9 * * *", "2026-06-25T09:01:00Z", "2026-06-26T09:00:00Z")]
    [InlineData("30 14 * * 1-5", "2026-06-25T14:30:00Z", "2026-06-26T14:30:00Z")] // Friday -> Monday
    [InlineData("0 0 1 * *", "2026-06-25T00:00:00Z", "2026-07-01T00:00:00Z")]
    [InlineData("0 */2 * * *", "2026-06-25T10:00:00Z", "2026-06-25T12:00:00Z")]
    [InlineData("15 10 * * *", "2026-06-25T10:14:00Z", "2026-06-25T10:15:00Z")]
    [InlineData("0 0 1 1 *", "2026-06-25T00:00:00Z", "2027-01-01T00:00:00Z")]
    public void GetNextOccurrence_ReturnsCorrectNextTime(string cronExpression, string startTime, string expectedNext)
    {
        var timing = new CronTiming(cronExpression);
        var start = DateTimeOffset.Parse(startTime, CultureInfo.InvariantCulture);
        var expected = DateTimeOffset.Parse(expectedNext, CultureInfo.InvariantCulture);

        var result = timing.GetNextOccurrence(start);

        Assert.NotNull(result);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void GetNextOccurrence_EveryMinute_NextMinute()
    {
        var timing = new CronTiming("* * * * *");
        var start = new DateTimeOffset(2026, 6, 25, 10, 30, 45, TimeSpan.Zero);

        var result = timing.GetNextOccurrence(start);

        Assert.Equal(new DateTimeOffset(2026, 6, 25, 10, 31, 0, TimeSpan.Zero), result);
    }

    [Theory]
    [InlineData("0,*/15 * * * *", "2026-06-25T10:07:00Z", "2026-06-25T10:15:00Z")] // list element "*/15"
    [InlineData("0,5-55/20 * * * *", "2026-06-25T10:00:00Z", "2026-06-25T10:05:00Z")] // list element "5-55/20"
    [InlineData("1-5/10 * * * *", "2026-06-25T10:00:00Z", "2026-06-25T10:01:00Z")] // range+step as a whole field
    public void GetNextOccurrence_StepInsideList_IsAllowed(string cronExpression, string startTime, string expectedNext)
    {
        var timing = new CronTiming(cronExpression);
        var start = DateTimeOffset.Parse(startTime, CultureInfo.InvariantCulture);
        var expected = DateTimeOffset.Parse(expectedNext, CultureInfo.InvariantCulture);

        var result = timing.GetNextOccurrence(start);

        Assert.NotNull(result);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("1/2147483647 * * * *")]
    [InlineData("1-59/2147483647 * * * *")]
    public void GetNextOccurrence_LargeStepDoesNotOverflow(string cronExpression)
    {
        var timing = new CronTiming(cronExpression);
        var start = new DateTimeOffset(2026, 6, 25, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            new DateTimeOffset(2026, 6, 25, 10, 1, 0, TimeSpan.Zero),
            timing.GetNextOccurrence(start));
    }

    [Fact]
    public void GetNextOccurrence_HourlyAtMinute0_NextHour()
    {
        var timing = new CronTiming("0 * * * *");
        var start = new DateTimeOffset(2026, 6, 25, 10, 15, 0, TimeSpan.Zero);

        var result = timing.GetNextOccurrence(start);

        Assert.Equal(new DateTimeOffset(2026, 6, 25, 11, 0, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void GetNextOccurrence_Every2Hours_CorrectIntervals()
    {
        var timing = new CronTiming("0 */2 * * *");

        // Test multiple intervals
        DateTimeOffset t1 = new(2026, 6, 25, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset t2 = new(2026, 6, 25, 2, 0, 0, TimeSpan.Zero);
        DateTimeOffset t3 = new(2026, 6, 25, 4, 0, 0, TimeSpan.Zero);
        DateTimeOffset t4 = new(2026, 6, 25, 22, 0, 0, TimeSpan.Zero);

        Assert.Equal(t2, timing.GetNextOccurrence(t1));
        Assert.Equal(t3, timing.GetNextOccurrence(t2));
        // From 04:00 → next slot is 06:00 same day
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 6, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(t3));
        // From 22:00 → next slot is 00:00 next day
        Assert.Equal(new DateTimeOffset(2026, 6, 26, 0, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(t4));
    }

    [Fact]
    public void GetNextOccurrence_WeekdayOnly_SkipsWeekend()
    {
        var timing = new CronTiming("0 9 * * 1-5"); // Mon-Fri at 9 AM

        // Friday June 26, 2026
        var friday = new DateTimeOffset(2026, 6, 26, 10, 0, 0, TimeSpan.Zero);
        var nextMonday = new DateTimeOffset(2026, 6, 29, 9, 0, 0, TimeSpan.Zero);

        Assert.Equal(nextMonday, timing.GetNextOccurrence(friday));
    }

    [Fact]
    public void GetNextOccurrence_FirstDayOfMonth_CorrectMonthTransition()
    {
        var timing = new CronTiming("0 0 1 * *");

        var june25 = new DateTimeOffset(2026, 6, 25, 12, 0, 0, TimeSpan.Zero);
        var july1 = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(july1, timing.GetNextOccurrence(june25));
    }

    [Fact]
    public void GetNextOccurrence_CommaSeparatedMinutes_MultipleValues()
    {
        var timing = new CronTiming("10,30,50 * * * *");
        var start = new DateTimeOffset(2026, 6, 25, 10, 15, 0, TimeSpan.Zero);

        var result = timing.GetNextOccurrence(start);

        Assert.Equal(new DateTimeOffset(2026, 6, 25, 10, 30, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public void GetNextOccurrence_RangeOfDays_MatchesCorrectly()
    {
        var timing = new CronTiming("0 12 1-15 * *"); // Noon on 1st-15th

        var midMonth = new DateTimeOffset(2026, 6, 20, 12, 0, 0, TimeSpan.Zero);
        // After June 20, next valid day is July 1 (1-15 range includes the 1st)
        var nextMonth = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(nextMonth, timing.GetNextOccurrence(midMonth));
    }

    [Fact]
    public void GetNextOccurrence_StepInRange_CorrectIntervals()
    {
        var timing = new CronTiming("0 9-17/2 * * *"); // Every 2 hours from 9-17 → slots: 9,11,13,15,17

        var morning = new DateTimeOffset(2026, 6, 25, 9, 0, 0, TimeSpan.Zero);
        var noon = new DateTimeOffset(2026, 6, 25, 11, 0, 0, TimeSpan.Zero);
        var afternoon = new DateTimeOffset(2026, 6, 25, 17, 0, 0, TimeSpan.Zero);

        // From 9:00 → next slot is 11:00
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 11, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(morning));
        // From 11:00 → next slot is 13:00 (not 17!)
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 13, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(noon));
        // From 17:00 → next slot is 9:00 next day
        Assert.Equal(new DateTimeOffset(2026, 6, 26, 9, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(afternoon));
    }

    [Fact]
    public void GetNextOccurrence_LargeInterval_CrossesYearBoundary()
    {
        var timing = new CronTiming("0 0 29 2 *"); // Leap day

        var normalYear = new DateTimeOffset(2026, 6, 25, 0, 0, 0, TimeSpan.Zero);
        var leapDay2028 = new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(leapDay2028, timing.GetNextOccurrence(normalYear));
    }

    [Fact]
    public void TimingName_UsesCustomName_WhenProvided()
    {
        var timing = new CronTiming("0 9 * * *", "Daily at 9 AM");
        Assert.Equal("Daily at 9 AM", timing.TimingName);
    }

    [Fact]
    public void TimingName_UsesDefaultName_WhenNotProvided()
    {
        var timing = new CronTiming("0 9 * * *");
        Assert.Equal("cron", timing.TimingName);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("* *")]
    [InlineData("* * * * * * *")] // 7 fields — there is no year field
    [InlineData("60 * * * *")]
    [InlineData("* 24 * * *")]
    [InlineData("* * 32 * *")]
    [InlineData("* * * 13 *")]
    [InlineData("abc * * * *")]
    [InlineData("5-3/2 * * * *")] // inverted range/step — must not be silently accepted
    public void Constructor_ThrowsFormatException_ForInvalidExpression(string invalidExpression)
    {
        CronTiming act() => new(invalidExpression);
        Assert.ThrowsAny<FormatException>((Func<CronTiming>)act);
    }

    [Fact]
    public void Constructor_InvertedRangeStep_ThrowsInsteadOfSilentNoMatch()
    {
        // "5-3/2" produces no values — an empty field must fail at construction time,
        // not turn into a timing that never matches (and kills the job silently).
        static CronTiming act() => new("5-3/2 * * * *");

        var ex = Assert.ThrowsAny<FormatException>(act);
        Assert.Contains("minute", ex.Message);
    }


    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_EmptyExpression_ThrowsCronParseException(string expression)
    {
        CronTiming act() => new(expression);

        Assert.Throws<CronParseException>(act);
    }

    [Fact]
    public void For_Factory_CreatesCronTimingWithName()
    {
        var timing = CronTiming.For("0 9 * * *", "Morning job");

        Assert.Equal("Morning job", timing.TimingName);
    }

    [Fact]
    public void GetNextOccurrence_Timezone_Aware()
    {
        // Test with timezone offset
        var tzOffset = TimeSpan.FromHours(2);
        var timing = new CronTiming("0 10 * * *");

        var dt = new DateTimeOffset(2026, 6, 25, 9, 30, 0, tzOffset);
        var expected = new DateTimeOffset(2026, 6, 25, 10, 0, 0, tzOffset);

        Assert.Equal(expected, timing.GetNextOccurrence(dt));
    }

    [Fact]
    public void GetNextOccurrence_BothDayConstraints_EitherMustMatch()
    {
        // Day of month AND day of week both specified — either may match (standard cron OR)
        var timing = new CronTiming("0 12 15 * 3"); // 12:00 on the 15th or on a Wednesday

        // June 15, 2026 is a Monday: day-of-month matches, but the 12:00 slot is already past
        var start = new DateTimeOffset(2026, 6, 15, 13, 0, 0, TimeSpan.Zero);

        // June 17, 2026 is a Wednesday → matches via day-of-week
        var expected = new DateTimeOffset(2026, 6, 17, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(expected, timing.GetNextOccurrence(start));
    }

    [Fact]
    public void GetNextOccurrence_FirstOrMonday_ORSemantics()
    {
        // "At 00:00 on day-of-month 1 and on Monday" — both fields restricted → either matches
        var timing = new CronTiming("0 0 1 * 1");

        // 2026-06-25 (Thu) → next Monday 2026-06-29
        Assert.Equal(new DateTimeOffset(2026, 6, 29, 0, 0, 0, TimeSpan.Zero),
            timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 0, 0, 0, TimeSpan.Zero)));

        // 2026-06-29 (Mon) → next is July 1st (Wed) via day-of-month
        Assert.Equal(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero),
            timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 29, 0, 0, 0, TimeSpan.Zero)));

        // 2026-07-01 (Wed) → next Monday 2026-07-06
        Assert.Equal(new DateTimeOffset(2026, 7, 6, 0, 0, 0, TimeSpan.Zero),
            timing.GetNextOccurrence(new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void GetNextOccurrence_MinuteStep_CorrectIntervals()
    {
        var timing = new CronTiming("*/15 * * * *"); // Every 15 minutes: 0, 15, 30, 45

        var start = new DateTimeOffset(2026, 6, 25, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 10, 15, 0, TimeSpan.Zero), timing.GetNextOccurrence(start));
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 10, 30, 0, TimeSpan.Zero), timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 10, 15, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 10, 45, 0, TimeSpan.Zero), timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 10, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 11, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 10, 45, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void GetNextOccurrence_HourRangeWithStep_CorrectSlots()
    {
        // Every 3 hours from 8-18 → slots: 8, 11, 14, 17
        var timing = new CronTiming("0 8-17/3 * * *");

        var start = new DateTimeOffset(2026, 6, 25, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 11, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(start));
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 14, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 11, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 17, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 14, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 6, 26, 8, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(new DateTimeOffset(2026, 6, 25, 17, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void GetNextOccurrence_Feb29_NextLeapYearWithinHorizon()
    {
        var timing = new CronTiming("0 0 29 2 *"); // Feb 29 only

        var jan2028 = new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2028, 2, 29, 0, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(jan2028));

        // From within 2028 (after Feb 29), the next leap day is 2032 — 4 years away.
        // The 28-year horizon still covers it, so the job keeps running instead of aborting.
        var mar2028 = new DateTimeOffset(2028, 3, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2032, 2, 29, 0, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(mar2028));
    }

    [Fact]
    public void GetNextOccurrence_Feb29_CenturyNonLeapYear_GapOfEightYears()
    {
        // 2100 is not a leap year (divisible by 100 but not by 400), so the
        // leap-day gap across that century is 8 years: 2096 → 2104.
        var timing = new CronTiming("0 0 29 2 *");

        var start = new DateTimeOffset(2097, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2104, 2, 29, 0, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(start));
    }

    [Fact]
    public void GetNextOccurrence_DayOfWeekWildcard_AnyDay()
    {
        var timing = new CronTiming("0 9 * * *"); // Any day at 9 AM

        var friday = new DateTimeOffset(2026, 6, 26, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 6, 27, 9, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(friday));
    }

    [Fact]
    public void GetNextOccurrence_FullRangeDayOfMonth_IsTreatedAsWildcard()
    {
        // Wildcard detection is value-based: a day-of-month range covering every day
        // (1-31) behaves like `*`, so the day is decided by day-of-week alone. Vixie
        // cron would fire every day here — the difference is intentional and documented
        // in CRON.md, and this test pins it against accidental changes.
        var timing = new CronTiming("0 0 1-31 * 1"); // Mondays

        var friday = new DateTimeOffset(2026, 6, 26, 10, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            new DateTimeOffset(2026, 6, 29, 0, 0, 0, TimeSpan.Zero),
            timing.GetNextOccurrence(friday));
    }

    [Fact]
    public void GetNextOccurrence_PreciseMinute_NonZeroSeconds()
    {
        // When seconds are non-zero, we should still land on the next minute boundary
        var timing = new CronTiming("30 * * * *");

        var start = new DateTimeOffset(2026, 6, 25, 10, 30, 30, TimeSpan.Zero);
        // Already past 10:30, so next is 11:30
        Assert.Equal(new DateTimeOffset(2026, 6, 25, 11, 30, 0, TimeSpan.Zero), timing.GetNextOccurrence(start));
    }

    [Fact]
    public void GetNextOccurrence_LastDayOfMonth_January()
    {
        var timing = new CronTiming("0 0 31 1 *"); // Jan 31 only

        var jan2026 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(jan2026));

        var feb2026 = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        // Next Jan 31 is 2027
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), timing.GetNextOccurrence(feb2026));
    }

    [Fact]
    public void GetNextOccurrence_NoValidSlot_ReturnsNull()
    {
        // February 30 doesn't exist — this expression can never match
        var timing = new CronTiming("0 0 30 2 *");

        var start = new DateTimeOffset(2026, 6, 25, 0, 0, 0, TimeSpan.Zero);
        var result = timing.GetNextOccurrence(start);

        Assert.Null(result);
    }

    [Theory]
    [InlineData("* * * * *", "cron")]
    [InlineData("0 0 * * *", "midnight")]
    [InlineData("*/5 * * * *", "five-min")]
    public void Constructor_StoresCustomNames(string expression, string name)
    {
        var timing = new CronTiming(expression, name);
        Assert.Equal(name, timing.TimingName);
    }

    [Fact]
    public void GetNextOccurrence_NearEndOfRepresentableRange_ReturnsNull()
    {
        // A DateTimeOffset cannot step past 9999-12-31, so the +1 minute start and the
        // 28-year horizon would overflow; the search reports "no next occurrence" instead
        // of throwing ArgumentOutOfRangeException.
        var timing = new CronTiming("* * * * *");

        Assert.Null(timing.GetNextOccurrence(new DateTimeOffset(9990, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Null(timing.GetNextOccurrence(new DateTimeOffset(9999, 12, 31, 23, 58, 0, TimeSpan.Zero)));
        Assert.Null(timing.GetNextOccurrence(
            new DateTimeOffset(9999, 12, 31, 23, 58, 0, TimeSpan.FromHours(12))));
    }

    [Fact]
    public void GetNextOccurrence_LastSearchableYear_StillSearches()
    {
        // 9970 + 28 = 9998, which stays representable even with a negative offset — the
        // leap-day search across 9971 must keep working there.
        var timing = new CronTiming("0 0 29 2 *");

        Assert.Equal(
            new DateTimeOffset(9972, 2, 29, 0, 0, 0, TimeSpan.FromHours(-12)),
            timing.GetNextOccurrence(new DateTimeOffset(9970, 6, 1, 0, 0, 0, TimeSpan.FromHours(-12))));
    }
}
