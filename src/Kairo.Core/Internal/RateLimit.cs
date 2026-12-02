namespace Kairo.Internal;

/// <summary>
/// A job type's rate limit: at most <see cref="Count"/> runs start per <see cref="Per"/>, for the whole type or
/// per key, with bursts of up to <see cref="Burst"/> runs.
/// </summary>
/// <remarks>
/// The limit has <see cref="Burst"/> permits, each a storage lock that a starting run takes for
/// <see cref="PermitDuration"/>. So at most Burst runs start in any such span, which is Count runs per Per on
/// average, spread out: 100 per minute with a burst of 1 is one start every 0.6 seconds.
/// </remarks>
internal sealed class RateLimit
{
    private readonly Func<string?, KairoSerializer, string>? _keySelector;

    public RateLimit(int count, TimeSpan per, int burst, Type? payloadType, Func<string?, KairoSerializer, string>? keySelector)
    {
        Count = count;
        Per = per;
        Burst = burst;
        PayloadType = payloadType;
        _keySelector = keySelector;
    }

    public int Count { get; }

    public TimeSpan Per { get; }

    public int Burst { get; }

    /// <summary>The payload type the key selector reads, or null when the limit is for the whole job type.</summary>
    public Type? PayloadType { get; }

    /// <summary>The time between two starts on average: <see cref="Per"/> divided by <see cref="Count"/>.</summary>
    public TimeSpan Spacing => Per / Count;

    /// <summary>How long a starting run holds its permit.</summary>
    public TimeSpan PermitDuration => Spacing * Burst;

    /// <summary>The key of a job: from its payload, or empty when the limit is for the whole job type.</summary>
    public string GetKey(string? payload, KairoSerializer serializer)
    {
        if (_keySelector is null)
        {
            return string.Empty;
        }

        return _keySelector(payload, serializer);
    }
}
