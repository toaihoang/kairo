using System.Globalization;
using Testcontainers.PostgreSql;

namespace Kairo.Benchmarks.Comparison;

/// <summary>
/// dotnet run -c Release -- [jobs] [libraries...]: Kairo, Hangfire and Quartz.NET run the same batch of jobs that
/// do nothing, each with 20 workers and its jobs in the same PostgreSQL container. Docker must run.
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        int jobCount = 2000;
        List<string> selected = new List<string>();
        foreach (string argument in args)
        {
            if (int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            {
                jobCount = count;
            }
            else
            {
                selected.Add(argument);
            }
        }

        List<ISchedulerRunner> runners = new List<ISchedulerRunner>
        {
            new KairoRunner(),
            new HangfireRunner(),
            new QuartzRunner(),
        };

        await using PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await postgres.StartAsync();

        Console.WriteLine($"{jobCount} jobs per library, {ComparisonSettings.WorkerCount} workers, jobs that do nothing, PostgreSQL 17.");
        Console.WriteLine();
        Console.WriteLine("| Library | Enqueue (jobs/s) | Run (jobs/s) | Total time |");
        Console.WriteLine("|---|---:|---:|---:|");

        foreach (ISchedulerRunner runner in runners)
        {
            if (selected.Count > 0 && !selected.Contains(runner.Name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            ThroughputResult result = await runner.MeasureAsync(postgres.GetConnectionString(), jobCount);
            Console.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {runner.Name} | {result.EnqueuePerSecond:N0} | {result.RunPerSecond:N0} | {result.Total.TotalSeconds:N2} s |"));
        }
    }
}
