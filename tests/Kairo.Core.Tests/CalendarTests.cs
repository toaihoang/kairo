using Kairo.Storage;
using Kairo.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kairo.Core.Tests;

public class CalendarTests
{
    // 1 January 2026 is a Thursday.
    private static readonly DateTimeOffset s_midnight = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly JobProbe _probe = new JobProbe();

    [Theory]
    [InlineData("2026-02-17T10:00:00", true)]
    [InlineData("2026-02-18T10:00:00", false)]
    public void ExcludeDate_ExcludesThatDayOnly(string localTime, bool expected)
    {
        JobCalendar calendar = new JobCalendar().ExcludeDate(new DateOnly(2026, 2, 17));

        Assert.Equal(expected, calendar.IsExcluded(Local(localTime)));
    }

    [Theory]
    [InlineData("2026-01-01T08:00:00", true)]
    [InlineData("2031-01-01T23:59:00", true)]
    [InlineData("2026-01-02T00:00:00", false)]
    public void ExcludeAnnualDate_ExcludesTheDayEveryYear(string localTime, bool expected)
    {
        JobCalendar calendar = new JobCalendar().ExcludeAnnualDate(1, 1);

        Assert.Equal(expected, calendar.IsExcluded(Local(localTime)));
    }

    [Theory]
    [InlineData("2026-01-03T12:00:00", true)]  // Saturday
    [InlineData("2026-01-04T12:00:00", true)]  // Sunday
    [InlineData("2026-01-05T12:00:00", false)] // Monday
    public void ExcludeDaysOfWeek_ExcludesThoseWeekdays(string localTime, bool expected)
    {
        JobCalendar calendar = new JobCalendar().ExcludeDaysOfWeek(DayOfWeek.Saturday, DayOfWeek.Sunday);

        Assert.Equal(expected, calendar.IsExcluded(Local(localTime)));
    }

    [Theory]
    [InlineData("2026-01-05T22:00:00", true)]  // start is included
    [InlineData("2026-01-05T23:30:00", true)]
    [InlineData("2026-01-06T05:59:00", true)]
    [InlineData("2026-01-06T06:00:00", false)] // end is not included
    [InlineData("2026-01-06T21:59:00", false)]
    public void ExcludeTimeRange_AcrossMidnight_ExcludesTheNight(string localTime, bool expected)
    {
        JobCalendar calendar = new JobCalendar().ExcludeTimeRange(new TimeOnly(22, 0), new TimeOnly(6, 0));

        Assert.Equal(expected, calendar.IsExcluded(Local(localTime)));
    }

    [Theory]
    [InlineData("2026-01-05T12:00:00", true)]
    [InlineData("2026-01-05T12:59:00", true)]
    [InlineData("2026-01-05T13:00:00", false)]
    [InlineData("2026-01-05T11:59:00", false)]
    public void ExcludeTimeRange_WithinADay_ExcludesTheRange(string localTime, bool expected)
    {
        JobCalendar calendar = new JobCalendar().ExcludeTimeRange(new TimeOnly(12, 0), new TimeOnly(13, 0));

        Assert.Equal(expected, calendar.IsExcluded(Local(localTime)));
    }

    [Fact]
    public void InvalidRules_AreRejected()
    {
        JobCalendar calendar = new JobCalendar();

        Assert.Throws<ArgumentOutOfRangeException>(() => calendar.ExcludeAnnualDate(2, 30));
        Assert.Throws<ArgumentOutOfRangeException>(() => calendar.ExcludeAnnualDate(13, 1));
        Assert.Throws<ArgumentException>(() => calendar.ExcludeTimeRange(new TimeOnly(9, 0), new TimeOnly(9, 0)));
        calendar.ExcludeAnnualDate(2, 29);
    }

    [Fact]
    public async Task RecurringJob_SkipsTheExcludedDay()
    {
        // The calendar is registered after the recurring job that uses it.
        await using KairoTestHost host = CreateHost(
            kairo => kairo
                .AddRecurringJob<RecordingJob>("nightly", schedule => schedule.DailyAt(2).ExcludeCalendar("holidays"))
                .AddCalendar("holidays", new JobCalendar().ExcludeDate(new DateOnly(2026, 1, 2))),
            s_midnight);

        Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromHours(2)));
        Assert.Equal(0, await host.AdvanceAsync(TimeSpan.FromDays(1)));
        Assert.Equal(1, await host.AdvanceAsync(TimeSpan.FromDays(1)));

        DateTimeOffset[] expected = new[] { s_midnight.AddHours(2), s_midnight.AddDays(2).AddHours(2) };
        Assert.Equal(expected, _probe.Runs.Select(run => run.ScheduledAt));
    }

    [Fact]
    public async Task RecurringJob_OnWeekdaysOnly_JumpsFromFridayToMonday()
    {
        DateTimeOffset fridayMorning = new DateTimeOffset(2026, 1, 2, 10, 0, 0, TimeSpan.Zero);
        await using KairoTestHost host = CreateHost(
            kairo => kairo
                .AddCalendar("weekend", new JobCalendar().ExcludeDaysOfWeek(DayOfWeek.Saturday, DayOfWeek.Sunday))
                .AddRecurringJob<RecordingJob>("report", schedule => schedule.DailyAt(9).ExcludeCalendar("weekend")),
            fridayMorning);

        await host.RunDueJobsAsync();

        RecurringJobRecord record = await GetRecurringJobAsync(host.Storage, "report");
        Assert.Equal(new DateTimeOffset(2026, 1, 5, 9, 0, 0, TimeSpan.Zero), record.NextRunAt);
    }

    [Fact]
    public async Task Calendar_SeesTheOccurrenceInTheScheduleTimeZone()
    {
        // 02:00 on 2 January in Ho Chi Minh City (UTC+7) is 19:00 UTC on 1 January.
        await using KairoTestHost host = CreateHost(
            kairo => kairo
                .AddCalendar("holidays", new JobCalendar().ExcludeDate(new DateOnly(2026, 1, 2)))
                .AddRecurringJob<RecordingJob>("nightly", schedule => schedule
                    .DailyAt(2)
                    .InTimeZone("Asia/Ho_Chi_Minh")
                    .ExcludeCalendar("holidays")),
            s_midnight);

        await host.RunDueJobsAsync();

        // The 2 January local occurrence is skipped; the next is 3 January 02:00 local.
        RecurringJobRecord record = await GetRecurringJobAsync(host.Storage, "nightly");
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 19, 0, 0, TimeSpan.Zero), record.NextRunAt);
    }

    [Fact]
    public async Task MissedOccurrences_ThatTheCalendarExcludes_AreNotCreated()
    {
        await using KairoTestHost host = CreateHost(
            kairo => kairo
                .AddCalendar("maintenance", new JobCalendar().ExcludeTimeRange(new TimeOnly(0, 2), new TimeOnly(0, 4)))
                .AddRecurringJob<RecordingJob>("tick", schedule => schedule
                    .EveryMinute()
                    .OnMisfire(Misfire.FireAll)
                    .ExcludeCalendar("maintenance")),
            s_midnight);
        await host.RunDueJobsAsync();

        // 00:01 to 00:05 are missed; 00:02 and 00:03 fall in the maintenance window.
        int runs = await host.AdvanceAsync(TimeSpan.FromMinutes(5.5));

        Assert.Equal(3, runs);
        DateTimeOffset[] expected = new[] { s_midnight.AddMinutes(1), s_midnight.AddMinutes(4), s_midnight.AddMinutes(5) };
        Assert.Equal(expected, _probe.Runs.Select(run => run.ScheduledAt).Order());
    }

    [Fact]
    public async Task CalendarThatExcludesEverything_StopsTheSchedule_WithoutFailing()
    {
        JobCalendar never = new JobCalendar().ExcludeDaysOfWeek(
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday);
        await using KairoTestHost host = CreateHost(
            kairo => kairo
                .AddCalendar("never", never)
                .AddRecurringJob<RecordingJob>("nightly", schedule => schedule.Daily().ExcludeCalendar("never")),
            s_midnight);

        Assert.Equal(0, await host.AdvanceAsync(TimeSpan.FromDays(3)));

        RecurringJobRecord record = await GetRecurringJobAsync(host.Storage, "nightly");
        Assert.Null(record.NextRunAt);
    }

    [Fact]
    public void UnknownCalendar_FailsAtStartup()
    {
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => CreateHost(
            kairo => kairo.AddRecurringJob<RecordingJob>("nightly", schedule => schedule.Daily().ExcludeCalendar("missing")),
            s_midnight));

        Assert.Contains("'missing'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SameCalendarNameTwice_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => CreateHost(
            kairo => kairo
                .AddCalendar("holidays", new JobCalendar())
                .AddCalendar("holidays", new JobCalendar()),
            s_midnight));
    }

    private static DateTimeOffset Local(string localTime)
    {
        DateTime dateTime = DateTime.Parse(localTime, System.Globalization.CultureInfo.InvariantCulture);
        return new DateTimeOffset(dateTime, TimeSpan.Zero);
    }

    private static async Task<RecurringJobRecord> GetRecurringJobAsync(IJobStorage storage, string name)
    {
        RecurringJobRecord? record = await storage.GetRecurringAsync(name, CancellationToken.None);
        Assert.NotNull(record);
        return record;
    }

    private KairoTestHost CreateHost(Action<KairoBuilder> configure, DateTimeOffset startTime)
    {
        return KairoTestHost.Create(configure, services => services.AddSingleton(_probe), startTime);
    }
}
