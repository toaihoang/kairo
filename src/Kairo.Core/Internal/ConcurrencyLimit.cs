namespace Kairo.Internal;

/// <summary>
/// A job type's concurrency limit: how many of its jobs may run at once, for the whole type or per key.
/// </summary>
internal sealed class ConcurrencyLimit
{
    private readonly Func<string?, KairoSerializer, string>? _keySelector;

    public ConcurrencyLimit(int maxConcurrent, Type? payloadType, Func<string?, KairoSerializer, string>? keySelector)
    {
        MaxConcurrent = maxConcurrent;
        PayloadType = payloadType;
        _keySelector = keySelector;
    }

    public int MaxConcurrent { get; }

    /// <summary>The payload type the key selector reads, or null when the limit is for the whole job type.</summary>
    public Type? PayloadType { get; }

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
