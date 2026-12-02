namespace Kairo.Internal;

/// <summary>
/// The occurrences of a recurring job: its cron schedule minus the times its calendars exclude.
/// </summary>
internal sealed class RecurringTimeline
{
    // Stops a search that would never end, for example when the calendars exclude every day.
    // An every-minute schedule needs 4,320 skips for a three-day holiday, far below this.
    private const int MaxExcludedInARow = 100_000;

    private readonly CronSchedule _schedule;
    private readonly IReadOnlyList<IJobCalendar> _calendars;

    public RecurringTimeline(CronSchedule schedule, IReadOnlyList<IJobCalendar> calendars)
    {
        _schedule = schedule;
        _calendars = calendars;
    }

    /// <summary>
    /// Returns the first included occurrence strictly after <paramref name="from"/>, or null when the schedule
    /// never fires again or the calendars exclude more than 100,000 occurrences in a row.
    /// </summary>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset from)
    {
        DateTimeOffset? occurrence = _schedule.GetNextOccurrence(from);
        int excludedInARow = 0;

        while (occurrence.HasValue && IsExcluded(occurrence.Value))
        {
            excludedInARow++;
            if (excludedInARow == MaxExcludedInARow)
            {
                return null;
            }

            occurrence = _schedule.GetNextOccurrence(occurrence.Value);
        }

        return occurrence;
    }

    /// <summary>True when a calendar excludes the occurrence, seen in the schedule's time zone.</summary>
    public bool IsExcluded(DateTimeOffset occurrence)
    {
        if (_calendars.Count == 0)
        {
            return false;
        }

        DateTimeOffset localTime = TimeZoneInfo.ConvertTime(occurrence, _schedule.TimeZone);
        foreach (IJobCalendar calendar in _calendars)
        {
            if (calendar.IsExcluded(localTime))
            {
                return true;
            }
        }

        return false;
    }
}
