using System.Globalization;

namespace Kairo.Chaos;

/// <summary>What one chaos run does, from the command line.</summary>
public sealed class ChaosSettings
{
    public List<string> Storages { get; } = new List<string>();

    /// <summary>How long servers are killed and restarted, per storage.</summary>
    public TimeSpan ChaosDuration { get; private set; } = TimeSpan.FromSeconds(60);

    /// <summary>The number of jobs enqueued during the chaos, per storage.</summary>
    public int JobCount { get; private set; } = 2000;

    /// <summary>The number of server processes that run at the same time.</summary>
    public int ServerCount { get; private set; } = 3;

    /// <summary>The number of jobs in each batch.</summary>
    public const int BatchSize = 20;

    /// <summary>The number of batches started during the chaos, per storage, each with <see cref="BatchSize"/> jobs.</summary>
    public int BatchCount { get; private set; } = 10;

    public static ChaosSettings Parse(IReadOnlyList<string> args)
    {
        ChaosSettings settings = new ChaosSettings();
        int index = 0;
        while (index < args.Count)
        {
            string argument = args[index];
            if (argument.StartsWith("--", StringComparison.Ordinal))
            {
                int value = ReadNumber(args, index);
                settings.SetOption(argument, value);
                index += 2;
                continue;
            }

            settings.Storages.Add(ChaosStorage.GetKnownName(argument));
            index++;
        }

        if (settings.Storages.Count == 0)
        {
            settings.Storages.AddRange(ChaosStorage.All);
        }

        return settings;
    }

    private void SetOption(string name, int value)
    {
        if (name == "--seconds")
        {
            ChaosDuration = TimeSpan.FromSeconds(value);
        }
        else if (name == "--jobs")
        {
            JobCount = value;
        }
        else if (name == "--batches")
        {
            BatchCount = value;
        }
        else if (name == "--servers")
        {
            if (value < 2)
            {
                throw new ArgumentException("--servers must be at least 2: one server is killed while the others run.");
            }

            ServerCount = value;
        }
        else
        {
            throw new ArgumentException($"Unknown option '{name}'. Use --seconds, --jobs, --batches or --servers.");
        }
    }

    private static int ReadNumber(IReadOnlyList<string> args, int optionIndex)
    {
        string name = args[optionIndex];
        if (optionIndex + 1 >= args.Count)
        {
            throw new ArgumentException($"{name} needs a number.");
        }

        string text = args[optionIndex + 1];
        bool isNumber = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value);
        if (!isNumber || value < 1)
        {
            throw new ArgumentException($"{name} needs a positive number, not '{text}'.");
        }

        return value;
    }
}
