namespace Kairo;

/// <summary>
/// Server-wide settings. Bind them from the "Kairo" configuration section, or set them in code
/// with <see cref="KairoBuilder.Configure"/>.
/// </summary>
public sealed class KairoOptions
{
    /// <summary>The usual configuration section of these options: "Kairo".</summary>
    public const string SectionName = "Kairo";

    /// <summary>The queue of jobs whose registration and <see cref="EnqueueOptions.Queue"/> name no other.</summary>
    public const string DefaultQueue = "default";

    /// <summary>The name of this server in leases and history. Defaults to machine name and process id.</summary>
    public string ServerName { get; set; } = Environment.MachineName + ":" + Environment.ProcessId;

    /// <summary>The queues this server processes, with their worker counts.</summary>
#pragma warning disable CA2227 // A settable collection lets configuration binding replace it.
    public Dictionary<string, QueueOptions> Queues { get; set; } = CreateDefaultQueues();
#pragma warning restore CA2227

    /// <summary>How often an idle worker looks for due jobs. Jobs enqueued in this process wake workers at once.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a worker owns a job before it must renew the lease. Renewal runs every third of this.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long shutdown waits for running jobs before cancelling them and giving them back.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>The longest time the recurring scheduler sleeps between checks.</summary>
    public TimeSpan RecurringPollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>An occurrence older than this is "missed", and <see cref="Misfire"/> decides what happens to it.</summary>
    public TimeSpan MisfireThreshold { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The application this server belongs to. The servers of one application elect a leader, and only
    /// the leader schedules the application's recurring jobs. Defaults to the host's application name
    /// (the entry assembly name), so set it only when one application runs under several names.
    /// </summary>
    public string? ApplicationName { get; set; }

    /// <summary>
    /// How often the server records in storage that it is alive. The leader also renews its leadership
    /// and looks for dead servers at this interval.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// A server without a heartbeat for this long is dead: the leader removes it, and the jobs it was
    /// running go to other servers at once instead of after <see cref="LeaseDuration"/>. A dead leader
    /// is replaced after this time too. Must be at least twice <see cref="HeartbeatInterval"/>.
    /// </summary>
    public TimeSpan ServerTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a succeeded job, with its history, is kept after it finished; <see langword="null"/> keeps it forever.
    /// An idempotency key is free again once its job is deleted.
    /// </summary>
    public TimeSpan? SucceededJobRetention { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a cancelled job is kept after it was cancelled; <see langword="null"/> keeps it forever.</summary>
    public TimeSpan? CancelledJobRetention { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// How long a dead-lettered job is kept, so its error can still be looked into; <see langword="null"/> keeps it forever.
    /// </summary>
    public TimeSpan? DeadLetteredJobRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a completed batch is kept after its last job finished; <see langword="null"/> keeps it forever.
    /// Continuations of the batch can be created until it is deleted. Its jobs follow their own retention.
    /// </summary>
    public TimeSpan? CompletedBatchRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How often the leader deletes the finished jobs that are past their retention. Retention applies to the
    /// whole storage: when several applications share one, the shortest retention of their leaders wins.
    /// </summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The number of attempts for jobs that do not set <see cref="JobOptions.MaxAttempts"/>.</summary>
    public int DefaultMaxAttempts { get; set; } = 5;

    private static Dictionary<string, QueueOptions> CreateDefaultQueues()
    {
        Dictionary<string, QueueOptions> queues = new Dictionary<string, QueueOptions>(StringComparer.Ordinal);
        queues.Add(DefaultQueue, new QueueOptions());
        return queues;
    }
}

/// <summary>Settings of one queue, in <see cref="KairoOptions.Queues"/>.</summary>
public sealed class QueueOptions
{
    /// <summary>The number of jobs from this queue that run at the same time on this server.</summary>
    public int WorkerCount { get; set; } = 10;
}
