namespace Kairo;

/// <summary>
/// Excludes times from recurring schedules, for example public holidays or a maintenance window.
/// Register a calendar with <see cref="KairoBuilder.AddCalendar"/> and use it with
/// <see cref="RecurringSchedule.ExcludeCalendar"/>. <see cref="JobCalendar"/> covers the common rules.
/// </summary>
public interface IJobCalendar
{
    /// <summary>
    /// True when a recurring job must not run at <paramref name="localTime"/>. The time is in the
    /// recurring job's time zone, so "1 January" means 1 January where the job is scheduled.
    /// </summary>
    bool IsExcluded(DateTimeOffset localTime);
}
