# Recurring jobs and calendars

## Schedules
```csharp
kairo.AddRecurringJob<CleanupJob>("cleanup", schedule => schedule.DailyAt(2, 30));
kairo.AddRecurringJob<ReportJob, ReportRequest>("weekly-report", new ReportRequest("sales"), schedule => schedule
    .Weekly(DayOfWeek.Monday, 8)
    .InTimeZone("Asia/Ho_Chi_Minh")
    .OnQueue("reports")
    .PreventOverlap());
```

Every helper produces a cron expression, so `DailyAt(2, 30)` is `Cron("30 2 * * *")`:

| Helper | Cron |
|---|---|
| `EverySeconds(15)` | `*/15 * * * * *` (6 fields: seconds first) |
| `EveryMinute()`, `EveryMinutes(5)` | `* * * * *`, `*/5 * * * *` |
| `Hourly()`, `HourlyAt(45)` | `0 * * * *`, `45 * * * *` |
| `Daily()`, `DailyAt(2, 30)` | `0 0 * * *`, `30 2 * * *` |
| `Weekly(DayOfWeek.Monday, 8)` | `0 8 * * 1` |
| `Monthly(15, 6, 5)` | `5 6 15 * *` |
| `Cron("...")` | any expression, including macros such as `@daily` |

- **Time zones.** `InTimeZone` takes an IANA or Windows id; the default is UTC. Daylight saving time is handled: a skipped local time runs at the next valid time, a repeated one runs once.
- **The name is the identity.** Each recurring job is stored under its name, so keep names stable. At startup every server saves its definitions; a recurring job keeps its next run time and pause state unless its schedule changed.
- **Prevent overlap.** With `PreventOverlap()`, an occurrence is skipped while the job of the previous occurrence has not finished, retries included.

## Missed occurrences
Occurrences are missed when no server runs, for example during a deploy. `OnMisfire` decides what happens to them; an occurrence is missed once it is older than `KairoOptions.MisfireThreshold` (1 minute):

| Policy | Behavior |
|---|---|
| `Misfire.FireOnce` (default) | One run for all missed occurrences, then back on schedule. |
| `Misfire.FireAll` | One run per missed occurrence, at most 100. |
| `Misfire.Skip` | Missed occurrences are dropped. |

## Calendars
A calendar removes times from schedules: public holidays, weekends, a maintenance window.

```csharp
JobCalendar holidays = new JobCalendar()
    .ExcludeAnnualDate(1, 1)                                   // every 1 January
    .ExcludeDates(new[] { new DateOnly(2026, 2, 16), new DateOnly(2026, 2, 17) })
    .ExcludeDaysOfWeek(DayOfWeek.Saturday, DayOfWeek.Sunday)
    .ExcludeTimeRange(new TimeOnly(1, 0), new TimeOnly(3, 0)); // 01:00–03:00, every day

services.AddKairo(kairo => kairo
    .AddCalendar("vn-holidays", holidays)
    .AddRecurringJob<PayrollJob>("payroll", schedule => schedule
        .DailyAt(8)
        .InTimeZone("Asia/Ho_Chi_Minh")
        .ExcludeCalendar("vn-holidays")));
```

- **Local time.** The calendar sees each occurrence in the schedule's time zone: "1 January" above is 1 January in Ho Chi Minh City, not in UTC.
- **Skipped, not moved.** An excluded occurrence does not run later; the job runs at the next occurrence the calendars allow.
- **Several calendars** can be excluded by one schedule. A time range whose start is later than its end crosses midnight (22:00–06:00).
- **Your own rules:** implement `IJobCalendar.IsExcluded(DateTimeOffset localTime)`.
- **Calendars live in code,** like jobs, so every server must register the same ones. A schedule that names an unknown calendar fails at startup.
- If the calendars exclude 100,000 occurrences in a row, the schedule stops instead of searching forever.
