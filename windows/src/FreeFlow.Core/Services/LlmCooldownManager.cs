using System.Globalization;

namespace FreeFlow.Core.Services;

/// <summary>
/// Tracks per-model rate-limit cooldowns so requests skip a rate-limited model.
/// Minute-level limits stay in memory; daily limits persist across restarts.
/// Port of Sources/LLMCooldownManager.swift.
/// </summary>
public sealed class LlmCooldownManager
{
    private static readonly TimeSpan DailyLimitThreshold = TimeSpan.FromHours(1);
    private const double DefaultReprobeCooldownSeconds = 60;

    private readonly IKeyValueStore _store;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public LlmCooldownManager(IKeyValueStore store, Func<DateTimeOffset>? now = null)
    {
        _store = store;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string StoreKey(string model) => "llm_cooldown_expiry_" + model;

    public bool IsInCooldown(string model)
    {
        lock (_lock)
        {
            var now = _now();
            if (_cooldowns.TryGetValue(model, out var until))
            {
                if (now < until) return true;
                _cooldowns.Remove(model);
            }

            if (PersistedExpiry(model) is { } persisted)
            {
                if (now < persisted) return true;
                _store.SetString(StoreKey(model), null);
            }

            return false;
        }
    }

    /// <summary>Returns the persisted daily-limit expiry for display in Settings.</summary>
    public DateTimeOffset? DailyLimitExpiry(string model)
    {
        lock (_lock)
        {
            var expiry = PersistedExpiry(model);
            return expiry is { } e && e > _now() ? e : null;
        }
    }

    public void SetCooldown(string model, double retryAfterSeconds, bool persist = false)
    {
        lock (_lock)
        {
            var expiry = _now().AddSeconds(retryAfterSeconds);
            if (persist || TimeSpan.FromSeconds(retryAfterSeconds) >= DailyLimitThreshold)
            {
                _store.SetString(StoreKey(model), expiry.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                _cooldowns[model] = expiry;
            }
        }
    }

    /// <summary>The primary when available, else an available fallback, else null (both cooling).</summary>
    public string? EffectivePrimary(string primary, string? fallback)
    {
        if (!IsInCooldown(primary)) return primary;
        if (fallback is null || IsInCooldown(fallback)) return null;
        return fallback;
    }

    private DateTimeOffset? PersistedExpiry(string model)
    {
        var raw = _store.GetString(StoreKey(model));
        if (raw is null || !long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) || ms <= 0) return null;
        return DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }

    /// <summary>
    /// Reads from a 429 response how long the model must cool down and whether it is a daily limit.
    /// Priority: exhausted daily request quota, then retry-after, then x-ratelimit-reset-tokens, then 60s.
    /// </summary>
    public static (double Seconds, bool IsDaily) RateLimitCooldown(Func<string, string?> header)
    {
        var remainingRaw = header("x-ratelimit-remaining-requests")?.Trim();
        if (remainingRaw is not null
            && double.TryParse(remainingRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var remaining)
            && remaining <= 0
            && header("x-ratelimit-reset-requests") is { } dailyRaw
            && ParseGroqDuration(dailyRaw) is { } dailyReset)
        {
            return (dailyReset, true);
        }

        if (header("retry-after") is { } retryAfter && ParseGroqDuration(retryAfter) is { } retry) return (retry, false);
        if (header("x-ratelimit-reset-tokens") is { } tokens && ParseGroqDuration(tokens) is { } tokenReset) return (tokenReset, false);
        return (DefaultReprobeCooldownSeconds, false);
    }

    /// <summary>Parses "2", "7.66s", "120ms", "2m59.56s", "1h0m0s". Null for malformed/negative/non-finite.</summary>
    public static double? ParseGroqDuration(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        if (IsPlainNumber(trimmed))
        {
            if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)) return null;
            return double.IsFinite(seconds) && seconds >= 0 ? seconds : null;
        }

        double total = 0;
        var buffer = new System.Text.StringBuilder();
        var matchedAnyUnit = false;
        var index = 0;
        while (index < trimmed.Length)
        {
            var c = trimmed[index];
            if (char.IsAsciiDigit(c) || c == '.')
            {
                buffer.Append(c);
                index++;
                continue;
            }

            if (!double.TryParse(buffer.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return null;
            buffer.Clear();
            if (string.CompareOrdinal(trimmed, index, "ms", 0, 2) == 0)
            {
                total += number / 1000.0;
                index += 2;
            }
            else if (c == 'h') { total += number * 3600.0; index++; }
            else if (c == 'm') { total += number * 60.0; index++; }
            else if (c == 's') { total += number; index++; }
            else return null;

            matchedAnyUnit = true;
        }

        if (buffer.Length != 0 || !matchedAnyUnit) return null;
        return double.IsFinite(total) && total >= 0 ? total : null;
    }

    private static bool IsPlainNumber(string value)
    {
        // Matches what Swift's Double(String) accepts for the header forms we care about,
        // including signs and exponents (rejected later when negative or non-finite).
        foreach (var c in value)
        {
            if (!(char.IsAsciiDigit(c) || c is '.' or '-' or '+' or 'e' or 'E')) return false;
        }

        return true;
    }
}
