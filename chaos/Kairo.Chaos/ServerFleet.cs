using System.Diagnostics;
using System.Globalization;

namespace Kairo.Chaos;

/// <summary>
/// The worker processes of one chaos run. Killing is a hard kill of the process, as a crash or a power cut,
/// so the server gets no chance to give its jobs back.
/// </summary>
public sealed class ServerFleet : IDisposable
{
    private readonly Dictionary<string, string> _environment;
    private readonly List<Process> _running = new List<Process>();
    private readonly List<int> _unexpectedExits = new List<int>();

    public ServerFleet(Dictionary<string, string> environment)
    {
        _environment = environment;
    }

    public int RunningCount => _running.Count;

    public int StartCount { get; private set; }

    public int KillCount { get; private set; }

    public int LeaderKillCount { get; private set; }

    /// <summary>The process ids of servers that stopped although nobody killed them.</summary>
    public IReadOnlyList<int> UnexpectedExits => _unexpectedExits;

    public void Start()
    {
        ProcessStartInfo startInfo = CreateStartInfo();
        foreach (KeyValuePair<string, string> variable in _environment)
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        Process? process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("The worker process did not start.");
        }

        _running.Add(process);
        StartCount++;
    }

    /// <summary>Starts servers until <paramref name="count"/> run.</summary>
    public void StartUntil(int count)
    {
        while (_running.Count < count)
        {
            Start();
        }
    }

    public Process? FindRunning(int processId)
    {
        foreach (Process process in _running)
        {
            if (process.Id == processId)
            {
                return process;
            }
        }

        return null;
    }

    public Process PickRandom()
    {
        int index = Random.Shared.Next(_running.Count);
        return _running[index];
    }

    public void Kill(Process process, bool isLeader)
    {
        KillAndWait(process);
        _running.Remove(process);
        KillCount++;
        if (isLeader)
        {
            LeaderKillCount++;
        }
    }

    /// <summary>Moves servers that stopped by themselves to <see cref="UnexpectedExits"/>.</summary>
    public void CollectUnexpectedExits()
    {
        List<Process> exited = new List<Process>();
        foreach (Process process in _running)
        {
            if (process.HasExited)
            {
                exited.Add(process);
            }
        }

        foreach (Process process in exited)
        {
            _unexpectedExits.Add(process.Id);
            _running.Remove(process);
            process.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (Process process in _running)
        {
            KillAndWait(process);
        }

        _running.Clear();
    }

    private static void KillAndWait(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }

        process.Dispose();
    }

    /// <summary>Runs this program again with the worker command, from the apphost or through dotnet.</summary>
    private static ProcessStartInfo CreateStartInfo()
    {
        string? processPath = Environment.ProcessPath;
        if (processPath is null)
        {
            throw new InvalidOperationException("The path of this program is unknown, so it cannot start workers.");
        }

        ProcessStartInfo startInfo = new ProcessStartInfo(processPath);
        startInfo.UseShellExecute = false;

        string programName = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(programName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(ServerFleet).Assembly.Location);
        }

        startInfo.ArgumentList.Add(ChaosWorker.Command);
        return startInfo;
    }

    /// <summary>The process id in a default server name, "machine:process id".</summary>
    public static int? ParseProcessId(string serverName)
    {
        int separator = serverName.LastIndexOf(':');
        if (separator < 0)
        {
            return null;
        }

        string text = serverName.Substring(separator + 1);
        bool isNumber = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int processId);
        if (!isNumber)
        {
            return null;
        }

        return processId;
    }
}
