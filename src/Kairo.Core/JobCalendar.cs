namespace Kairo;

/// <summary>
/// A calendar of excluded dates, weekdays and daily time ranges. A time is excluded when any rule matches.
/// </summary>
/// <example>
/// <code>
/// JobCalendar holidays = new JobCalendar()
///     .ExcludeAnnualDate(1, 1)                        // New Year's Day, every year
///     .ExcludeDate(new DateOnly(2026, 2, 17))         // Lunar New Year 2026
///     .ExcludeDaysOfWeek(DayOfWeek.Saturday, DayOfWeek.Sunday);
///
/// kairo.AddCalendar("vn-holidays", holidays)
///      .AddRecurringJob&lt;PayrollJob&gt;("payroll", s => s.DailyAt(8).InTimeZone("Asia/Ho_Chi_Minh").ExcludeCalendar("vn-holidays"));
/// </code>
/// </example>
public sealed class JobCalendar : IJobCalendar
{
    private readonly HashSet<DateOnly> _dates = new HashSet<DateOnly>();
    private readonly HashSet<AnnualDate> _annualDates = new HashSet<AnnualDate>();
    private readonly HashSet<DayOfWeek> _daysOfWeek = new HashSet<DayOfWeek>();
    private readonly List<TimeRange> _timeRanges = new List<TimeRange>();

    /// <summary>Excludes one day.</summary>
    public JobCalendar ExcludeDate(DateOnly date)
    {
        _dates.Add(date);
        return this;
    }

    /// <summary>Excludes several days, for example a list of public holidays.</summary>
    public JobCalendar ExcludeDates(IEnumerable<DateOnly> dates)
    {
        ArgumentNullException.ThrowIfNull(dates);
        foreach (DateOnly date in dates)
        {
            _dates.Add(date);
        }

        return this;
    }

    /// <summary>Excludes the same day every year, for example 1 January. 29 February is excluded only in leap years.</summary>
    public JobCalendar ExcludeAnnualDate(int month, int day)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(month, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(month, 12);

        // 2024 is a leap year, so it accepts every valid month and day, including 29 February.
        int daysInMonth = DateTime.DaysInMonth(2024, month);
        ArgumentOutOfRangeException.ThrowIfLessThan(day, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(day, daysInMonth);

        _annualDates.Add(new AnnualDate(month, day));
        return this;
    }

    /// <summary>Excludes whole weekdays, for example Saturday and Sunday.</summary>
    public JobCalendar ExcludeDaysOfWeek(params DayOfWeek[] days)
    {
        ArgumentNullException.ThrowIfNull(days);
        foreach (DayOfWeek day in days)
        {
            _daysOfWeek.Add(day);
        }

        return this;
    }

    /// <summary>
    /// Excludes a time range on every day, from <paramref name="start"/> (included) to <paramref name="end"/>
    /// (not included). When <paramref name="start"/> is later than <paramref name="end"/>, the range crosses
    /// midnight: 22:00–06:00 excludes the night.
    /// </summary>
    public JobCalendar ExcludeTimeRange(TimeOnly start, TimeOnly end)
    {
        if (start == end)
        {
            throw new ArgumentException("The start and end of a time range must differ.", nameof(end));
        }

        _timeRanges.Add(new TimeRange(start, end));
        return this;
    }

    /// <inheritdoc/>
    public bool IsExcluded(DateTimeOffset localTime)
    {
        DateOnly date = DateOnly.FromDateTime(localTime.DateTime);
        if (_dates.Contains(date))
        {
            return true;
        }

        if (_annualDates.Contains(new AnnualDate(date.Month, date.Day)))
        {
            return true;
        }

        if (_daysOfWeek.Contains(date.DayOfWeek))
        {
            return true;
        }

        TimeOnly time = TimeOnly.FromDateTime(localTime.DateTime);
        foreach (TimeRange range in _timeRanges)
        {
            if (range.Contains(time))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record AnnualDate(int Month, int Day);

    private sealed record TimeRange(TimeOnly Start, TimeOnly End)
    {
        public bool Contains(TimeOnly time)
        {
            bool crossesMidnight = Start > End;
            if (crossesMidnight)
            {
                return time >= Start || time < End;
            }

            return time >= Start && time < End;
        }
    }
}
