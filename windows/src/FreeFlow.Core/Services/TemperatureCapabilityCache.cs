using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreeFlow.Core.Services;

public enum TemperatureCapability
{
    Supported,
    Unsupported,
}

/// <summary>
/// Remembers, per endpoint/credential/options digest, whether a provider accepts
/// "temperature". Only a SHA-256 digest is persisted, never prompts or keys.
/// Port of Sources/TemperatureCapabilityCache.swift.
/// </summary>
public sealed class TemperatureCapabilityCache
{
    private sealed record Entry(string Digest, TemperatureCapability Capability, DateTimeOffset ObservedAt);

    public readonly record struct Observation(TemperatureCapability? Capability, string? Digest, ulong Revision);

    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private const int Limit = 128;
    private readonly IKeyValueStore _store;
    private readonly string _key;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ulong> _revisions = new(StringComparer.Ordinal);

    public TemperatureCapabilityCache(IKeyValueStore store, string key = "llm_temperature_capabilities_v1", Func<DateTimeOffset>? now = null)
    {
        _store = store;
        _key = key;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public TemperatureCapability? CapabilityFor(LlmRequest request)
    {
        lock (_lock)
        {
            var digest = Digest(request);
            if (digest is null) return null;
            return FreshEntry(digest)?.Capability;
        }
    }

    public Observation BeginObservation(LlmRequest request)
    {
        lock (_lock)
        {
            var digest = Digest(request);
            if (digest is null) return new Observation(null, null, 0);
            _revisions.TryGetValue(digest, out var previous);
            var revision = unchecked(previous + 1);
            _revisions[digest] = revision;
            return new Observation(FreshEntry(digest)?.Capability, digest, revision);
        }
    }

    public void Record(TemperatureCapability capability, LlmRequest request, Observation? observation = null)
    {
        lock (_lock)
        {
            var digest = Digest(request);
            if (digest is null) return;
            if (observation is { } obs)
            {
                _revisions.TryGetValue(digest, out var current);
                if (obs.Digest != digest || obs.Revision != current) return;
            }

            var entries = Load() ?? [];
            var existing = entries.FirstOrDefault(e => e.Digest == digest);
            if (existing is not null && existing.Capability == capability)
            {
                var age = _now() - existing.ObservedAt;
                if (age >= TimeSpan.Zero && age < Lifetime / 2) return;
            }

            entries.RemoveAll(e => e.Digest == digest);
            entries.Add(new Entry(digest, capability, _now()));
            entries.Sort((a, b) => b.ObservedAt.CompareTo(a.ObservedAt));
            if (entries.Count > Limit) entries = entries.Take(Limit).ToList();
            _store.SetString(_key, JsonSerializer.Serialize(entries));
        }
    }

    private Entry? FreshEntry(string digest)
    {
        var entry = Load()?.FirstOrDefault(e => e.Digest == digest);
        if (entry is null) return null;
        var age = _now() - entry.ObservedAt;
        return age >= TimeSpan.Zero && age < Lifetime ? entry : null;
    }

    private List<Entry>? Load()
    {
        var raw = _store.GetString(_key);
        if (raw is null) return null;
        try
        {
            var entries = JsonSerializer.Deserialize<List<Entry>>(raw);
            return entries is null || entries.Count > Limit ? null : entries;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? Digest(LlmRequest request)
    {
        var payload = request.JsonBody;
        if (payload is null || !payload.TryGetPropertyValue("temperature", out var temperature)) return null;
        var excluded = new HashSet<string>(["messages", "prompt", "input"], StringComparer.Ordinal);
        var options = new JsonObject();
        foreach (var (name, value) in payload)
        {
            if (!excluded.Contains(name)) options[name] = value?.DeepClone();
        }

        var auth = new JsonArray();
        foreach (var (name, value) in request.Headers
                     .Where(h => h.Key.ToLowerInvariant() is "authorization" or "api-key" or "x-api-key")
                     .Select(h => (h.Key.ToLowerInvariant(), h.Value))
                     .OrderBy(h => h.Item1, StringComparer.Ordinal))
        {
            auth.Add(new JsonArray(name, value));
        }

        var identity = new JsonObject
        {
            ["url"] = request.Url.AbsoluteUri,
            ["auth"] = auth,
            ["options"] = options,
            ["temperature"] = temperature?.DeepClone(),
        };
        var canonical = Canonicalize(identity);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(hash);
    }

    private static string Canonicalize(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null";
            case JsonObject obj:
                return "{" + string.Join(",", obj
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonicalize(p.Value))) + "}";
            case JsonArray array:
                return "[" + string.Join(",", array.Select(Canonicalize)) + "]";
            default:
                var value = (JsonValue)node;
                if (value.TryGetValue<double>(out var d)) return d.ToString("R", CultureInfo.InvariantCulture);
                return node.ToJsonString();
        }
    }
}
