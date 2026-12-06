namespace FreeFlow.Core;

/// <summary>Small persisted key/value store for non-secret app state (cooldowns, capability cache).</summary>
public interface IKeyValueStore
{
    string? GetString(string key);
    void SetString(string key, string? value);
}

/// <summary>In-memory store used by tests and as a fallback when disk storage is unavailable.</summary>
public sealed class InMemoryKeyValueStore : IKeyValueStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public string? GetString(string key)
    {
        lock (_lock) return _values.TryGetValue(key, out var value) ? value : null;
    }

    public void SetString(string key, string? value)
    {
        lock (_lock)
        {
            if (value is null) _values.Remove(key);
            else _values[key] = value;
        }
    }
}
