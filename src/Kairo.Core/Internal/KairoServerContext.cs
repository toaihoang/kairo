using System.Reflection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Kairo.Internal;

/// <summary>
/// The identity of this server process. The owner id is unique per start, so a restarted
/// process never mistakes the leases of its previous run for its own.
/// </summary>
internal sealed class KairoServerContext
{
    private const string FallbackApplicationName = "kairo";

    // The host environment is missing when Kairo runs without a host, for example in KairoTestHost.
    public KairoServerContext(IOptions<KairoOptions> options, IHostEnvironment? hostEnvironment = null)
    {
        Options = options.Value;
        Owner = $"{Options.ServerName}:{Guid.NewGuid():N}";
        ApplicationName = ResolveApplicationName(Options, hostEnvironment);
    }

    public KairoOptions Options { get; }

    /// <summary>The lease owner id of this server; also its id in the server registry.</summary>
    public string Owner { get; }

    /// <summary>The servers of one application share a leader.</summary>
    public string ApplicationName { get; }

    public TimeSpan LeaseRenewInterval => Options.LeaseDuration / 3;

    private static string ResolveApplicationName(KairoOptions options, IHostEnvironment? hostEnvironment)
    {
        if (!string.IsNullOrWhiteSpace(options.ApplicationName))
        {
            return options.ApplicationName;
        }

        if (hostEnvironment is not null && !string.IsNullOrWhiteSpace(hostEnvironment.ApplicationName))
        {
            return hostEnvironment.ApplicationName;
        }

        string? entryAssemblyName = Assembly.GetEntryAssembly()?.GetName().Name;
        if (!string.IsNullOrWhiteSpace(entryAssemblyName))
        {
            return entryAssemblyName;
        }

        return FallbackApplicationName;
    }
}
