using Kairo.Internal;

namespace Kairo;

/// <summary>
/// Settings for one job type, given when the job is registered with <see cref="KairoBuilder.AddJob{TJob}(string?, Action{JobOptions}?)"/>.
/// </summary>
public sealed class JobOptions
{
    /// <summary>The default queue for this job. <see cref="EnqueueOptions.Queue"/> overrides it.</summary>
    public string? Queue { get; set; }

    /// <summary>The total number of attempts, including the first one. Defaults to <see cref="KairoOptions.DefaultMaxAttempts"/>.</summary>
    public int? MaxAttempts { get; set; }

    /// <summary>The wait between a failed attempt and the next one.</summary>
    public Backoff Backoff { get; set; } = Backoff.Exponential(TimeSpan.FromSeconds(15), TimeSpan.FromHours(1));

    /// <summary>When set, an attempt that runs longer is cancelled and counts as failed.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Decides whether an exception is retried. When <see langword="null"/>, every exception is retried.</summary>
    public Func<Exception, bool>? RetryWhen { get; set; }

    /// <summary>
    /// How long a job waits before it tries again when its concurrency limit is reached
    /// (see <see cref="LimitConcurrency(int)"/>). The wait does not count as an attempt.
    /// </summary>
    public TimeSpan ConcurrencyRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal ConcurrencyLimit? ConcurrencyLimit { get; private set; }

    internal RateLimit? RateLimit { get; private set; }

    /// <summary>
    /// Lets at most <paramref name="maxConcurrent"/> jobs of this type run at the same time, on all servers together.
    /// <c>LimitConcurrency(1)</c> makes the job a mutex: a second run waits until the first ends.
    /// </summary>
    public JobOptions LimitConcurrency(int maxConcurrent)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);
        ConcurrencyLimit = new ConcurrencyLimit(maxConcurrent, payloadType: null, keySelector: null);
        return this;
    }

    /// <summary>
    /// Lets at most <paramref name="maxConcurrent"/> jobs of this type run at the same time for each key that
    /// <paramref name="keySelector"/> returns, on all servers together. For example, one import per customer:
    /// <c>LimitConcurrency&lt;Import&gt;(import =&gt; import.CustomerId, 1)</c>. Jobs with different keys run in parallel.
    /// </summary>
    /// <typeparam name="TPayload">The job's payload type, as in <c>AddJob&lt;TJob, TPayload&gt;</c>.</typeparam>
    public JobOptions LimitConcurrency<TPayload>(Func<TPayload, string> keySelector, int maxConcurrent = 1)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);

        string SelectKey(string? payload, KairoSerializer serializer)
        {
            TPayload value = serializer.Deserialize<TPayload>(payload);
            return keySelector(value);
        }

        ConcurrencyLimit = new ConcurrencyLimit(maxConcurrent, typeof(TPayload), SelectKey);
        return this;
    }

    /// <summary>
    /// Lets at most <paramref name="count"/> jobs of this type start per <paramref name="per"/>, on all servers together.
    /// The starts are spread out: 100 per minute is one start every 0.6 seconds. <paramref name="burst"/> lets up to
    /// that many start at once, and then waits longer, so the average stays the same. A job that must wait is
    /// scheduled again without using an attempt.
    /// </summary>
    public JobOptions LimitRate(int count, TimeSpan per, int burst = 1)
    {
        ValidateRate(count, per, burst);
        RateLimit = new RateLimit(count, per, burst, payloadType: null, keySelector: null);
        return this;
    }

    /// <summary>
    /// Like <see cref="LimitRate(int, TimeSpan, int)"/>, for each key that <paramref name="keySelector"/> returns. For
    /// example, 10 calls per minute to each customer's API: <c>LimitRate&lt;Order&gt;(order =&gt; order.CustomerId, 10, TimeSpan.FromMinutes(1))</c>.
    /// </summary>
    /// <typeparam name="TPayload">The job's payload type, as in <c>AddJob&lt;TJob, TPayload&gt;</c>.</typeparam>
    public JobOptions LimitRate<TPayload>(Func<TPayload, string> keySelector, int count, TimeSpan per, int burst = 1)
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        ValidateRate(count, per, burst);

        string SelectKey(string? payload, KairoSerializer serializer)
        {
            TPayload value = serializer.Deserialize<TPayload>(payload);
            return keySelector(value);
        }

        RateLimit = new RateLimit(count, per, burst, typeof(TPayload), SelectKey);
        return this;
    }

    private static void ValidateRate(int count, TimeSpan per, int burst)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(per, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(burst, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(burst, count);
    }

    internal bool ShouldRetry(Exception exception)
    {
        if (RetryWhen is null)
        {
            return true;
        }

        return RetryWhen(exception);
    }
}
