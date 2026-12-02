using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;

namespace Kairo.Benchmarks;

/// <summary>
/// <para>dotnet run -c Release -- throughput [jobs] [storages...]: jobs per second of a real server, end to end.</para>
/// <para>dotnet run -c Release -- [BenchmarkDotNet options]: the storage operations, with BenchmarkDotNet.</para>
/// Docker must run: PostgreSQL, SQL Server and Redis start in containers.
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "throughput")
        {
            await ThroughputRunner.RunAsync(args.Skip(1).ToList());
            return;
        }

        // In process, so the database containers start once for every benchmark case.
        IConfig config = DefaultConfig.Instance.AddJob(Job.ShortRun.WithToolchain(InProcessEmitToolchain.Instance));
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
    }
}
