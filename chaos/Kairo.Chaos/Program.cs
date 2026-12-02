namespace Kairo.Chaos;

/// <summary>
/// <para>dotnet run -c Release -- [storages...] [--seconds N] [--jobs N] [--servers N]: the chaos test.</para>
/// <para>dotnet run -c Release -- worker: one Kairo server; the chaos test starts these itself.</para>
/// Docker must run: PostgreSQL, SQL Server and Redis start in containers.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == ChaosWorker.Command)
        {
            await ChaosWorker.RunAsync();
            return 0;
        }

        ChaosSettings settings;
        try
        {
            settings = ChaosSettings.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        bool passed = await ChaosRunner.RunAsync(settings);
        return passed ? 0 : 1;
    }
}
