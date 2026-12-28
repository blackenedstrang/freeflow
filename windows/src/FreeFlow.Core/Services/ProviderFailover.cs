using FreeFlow.Core.Settings;

namespace FreeFlow.Core.Services;

/// <summary>Anything that can turn recorded audio into text (one provider).</summary>
public interface ITranscriber
{
    Task<string> TranscribeAsync(byte[] audioData, string fileName, CancellationToken cancellationToken);
}

/// <summary>One step in a failover chain. <paramref name="IsBackup"/> is false only for the main provider.</summary>
public sealed record TranscriptionProvider(string Label, string CooldownKey, ITranscriber Service, bool IsBackup);

/// <summary>
/// Tries the main transcription provider, then each backup in order, moving on only when a provider
/// answers HTTP 429 (rate limit or quota). A provider that was rate limited is skipped until its
/// cooldown ends. Other errors are not failed over: they would fail the same way elsewhere or
/// indicate a configuration problem the user should see.
/// </summary>
public sealed class FailoverTranscriber
{
    /// <summary>Longest time a rate-limited transcription provider is skipped (15 minutes).</summary>
    public const double MaxCooldownSeconds = 15 * 60;

    private readonly IReadOnlyList<TranscriptionProvider> _providers;
    private readonly LlmCooldownManager _cooldowns;

    public FailoverTranscriber(IReadOnlyList<TranscriptionProvider> providers, LlmCooldownManager cooldowns)
    {
        if (providers.Count == 0) throw new ArgumentException("At least one provider is required.", nameof(providers));
        _providers = providers;
        _cooldowns = cooldowns;
    }

    public async Task<(string Text, TranscriptionProvider Provider)> TranscribeAsync(byte[] audioData, string fileName, CancellationToken cancellationToken)
    {
        var candidates = _providers.Where(p => !_cooldowns.IsInCooldown(p.CooldownKey)).ToList();
        // Everyone is cooling down: the estimate may be stale, so try them all rather than fail without asking.
        if (candidates.Count == 0) candidates = _providers.ToList();
        TranscriptionException? lastRateLimit = null;
        foreach (var provider in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var text = await provider.Service.TranscribeAsync(audioData, fileName, cancellationToken).ConfigureAwait(false);
                return (text, provider);
            }
            catch (TranscriptionException ex) when (ex.IsRateLimited)
            {
                // Capped and never persisted: the main provider is retried at least every 15 minutes,
                // so a plan upgrade or an early reset is picked up without restarting the app.
                _cooldowns.SetCooldown(provider.CooldownKey, Math.Min(ex.RetryAfterSeconds, MaxCooldownSeconds), persist: false);
                lastRateLimit = ex;
            }
            catch (Exception ex) when (lastRateLimit is not null && provider.IsBackup && ex is not OperationCanceledException)
            {
                // The main provider is already rate limited: a broken backup (bad key, timeout, 5xx)
                // must not end the chain while later backups may still work.
            }
        }

        throw lastRateLimit!;
    }
}

/// <summary>
/// Cleanup / Edit Mode / translation across the main provider and backups. Moves to the next
/// provider only when the current one is rate limited (429, or every model cooling down).
/// </summary>
public sealed class FailoverPostProcessor : IPostProcessor
{
    private readonly IReadOnlyList<(string Label, IPostProcessor Service)> _providers;

    /// <param name="providers">Main provider first, then backups in order.</param>
    public FailoverPostProcessor(IReadOnlyList<(string Label, IPostProcessor Service)> providers)
    {
        if (providers.Count == 0) throw new ArgumentException("At least one provider is required.", nameof(providers));
        _providers = providers;
    }

    /// <summary>Label of the backup that produced the last result, or null when the main provider did.</summary>
    public string? LastBackupLabel { get; private set; }

    public Task<PostProcessingResult> PostProcessAsync(
        string transcript,
        string contextSummary,
        string customVocabulary,
        string customSystemPrompt = "",
        string outputLanguage = "",
        string dictationLanguage = "",
        Func<string>? contextSummaryProvider = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(s => s.PostProcessAsync(transcript, contextSummary, customVocabulary, customSystemPrompt, outputLanguage, dictationLanguage, contextSummaryProvider, cancellationToken), cancellationToken);

    public Task<PostProcessingResult> TranslateVerbatimAsync(string transcript, string targetLanguage, CancellationToken cancellationToken = default) =>
        RunAsync(s => s.TranslateVerbatimAsync(transcript, targetLanguage, cancellationToken), cancellationToken);

    public Task<PostProcessingResult> CommandTransformAsync(
        string selectedText,
        string voiceCommand,
        string contextSummary,
        string customVocabulary,
        string outputLanguage = "",
        Func<string>? contextSummaryProvider = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(s => s.CommandTransformAsync(selectedText, voiceCommand, contextSummary, customVocabulary, outputLanguage, contextSummaryProvider, cancellationToken), cancellationToken);

    public static bool IsRateLimit(PostProcessingException error) =>
        error.Kind == PostProcessingErrorKind.RateLimited
        || (error.Kind == PostProcessingErrorKind.RequestFailed && error.StatusCode == 429);

    private async Task<PostProcessingResult> RunAsync(Func<IPostProcessor, Task<PostProcessingResult>> operation, CancellationToken cancellationToken)
    {
        LastBackupLabel = null;
        var rateLimited = false;
        for (var i = 0; i < _providers.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isLast = i == _providers.Count - 1;
            try
            {
                var result = await operation(_providers[i].Service).ConfigureAwait(false);
                if (result.RateLimited && !isLast)
                {
                    rateLimited = true;
                    continue;
                }

                LastBackupLabel = i == 0 || result.RateLimited ? null : _providers[i].Label;
                return result;
            }
            catch (PostProcessingException error) when (IsRateLimit(error) && !isLast)
            {
                rateLimited = true;
            }
            catch (Exception error) when (rateLimited && i > 0 && !isLast && error is not OperationCanceledException)
            {
                // After a rate limit, a broken backup must not end the chain while later backups may work.
            }
        }

        throw new InvalidOperationException("Unreachable: the last provider always returns or throws.");
    }
}

/// <summary>Context inference across the main provider and backups (next one only on HTTP 429).</summary>
public static class ContextFailover
{
    public static async Task<(DictationContext Context, string? BackupLabel)> InferAsync(
        IReadOnlyList<(string Label, ContextInferenceService Service)> providers,
        ForegroundSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (providers.Count == 0) throw new ArgumentException("At least one provider is required.", nameof(providers));
        var rateLimitedSoFar = false;
        for (var i = 0; i < providers.Count; i++)
        {
            var (label, service) = providers[i];
            var context = await service.InferAsync(snapshot, cancellationToken).ConfigureAwait(false);
            var rateLimited = service.LastFailure is { Kind: ContextInferenceFailureKind.HttpStatus, Status: 429 };
            // After a rate limit, any failing backup (not just a rate-limited one) moves on to the next.
            var failedBackup = rateLimitedSoFar && i > 0 && service.LastFailure is not null;
            rateLimitedSoFar |= rateLimited;
            if ((!rateLimited && !failedBackup) || i == providers.Count - 1 || cancellationToken.IsCancellationRequested)
            {
                return (context, i == 0 || service.LastFailure is not null ? null : label);
            }
        }

        throw new InvalidOperationException("Unreachable: the last provider always returns.");
    }
}

/// <summary>Validation and naming for the backup-provider list.</summary>
public static class ProviderRoster
{
    /// <summary>"host" or "host:port" of a provider URL, lowercase; null when the URL is empty or invalid.</summary>
    public static string? ServiceOf(string url)
    {
        if (url.Trim().Length == 0) return null;
        try
        {
            return ProviderUrls.NormalizedBaseUrl(url).Authority.ToLowerInvariant();
        }
        catch (TranscriptionException)
        {
            return null;
        }
    }

    public static string DisplayName(BackupProvider backup, int index) =>
        backup.Name.Trim().Length != 0 ? backup.Name.Trim() : $"Backup {index + 1}";

    /// <summary>
    /// Returns a user-facing problem with the backup list, or null when it is valid. Every backup must
    /// be a different service from the main provider and from the other backups: spreading usage over
    /// several accounts or keys of one provider to get around its limits breaks its terms (for example
    /// Groq's Acceptable Use Policy), and keys of one organization share one limit anyway.
    /// </summary>
    public static string? Validate(AppSettings settings)
    {
        var primaryServices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in new[] { settings.ApiBaseUrl, settings.TranscriptionApiUrl })
        {
            if (ServiceOf(url) is { } service) primaryServices.Add(service);
        }

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < settings.BackupProviders.Count; i++)
        {
            var backup = settings.BackupProviders[i];
            var name = DisplayName(backup, i);
            if (backup.Name.Trim().Length == 0) return $"Give backup provider {i + 1} a name.";
            if (!backup.HandlesTranscription && !backup.HandlesChat) return $"{name}: enter a transcription URL, a chat URL, or both.";
            var services = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (url, model, what) in new[]
                     {
                         (backup.TranscriptionBaseUrl, backup.TranscriptionModel, "transcription"),
                         (backup.ChatBaseUrl, backup.ChatModel, "chat"),
                     })
            {
                if (url.Trim().Length == 0) continue;
                if (ServiceOf(url) is not { } service) return $"{name}: the {what} URL must be a valid http or https address.";
                if (model.Trim().Length == 0) return $"{name}: enter a {what} model.";
                services.Add(service);
            }

            foreach (var service in services)
            {
                if (primaryServices.Contains(service))
                {
                    return $"{name} uses the same service as your main provider ({service}). Add a different provider instead: "
                        + "using several accounts or keys of one provider to get around its rate limits breaks most providers' terms "
                        + "(Groq's Acceptable Use Policy forbids it), and keys in one organization share the same limit.";
                }

                if (seen.TryGetValue(service, out var other))
                {
                    return $"{other} and {name} use the same service ({service}). Each backup must be a different provider.";
                }
            }

            foreach (var service in services) seen[service] = name;
        }

        return null;
    }

    /// <summary>True when every URL of the entry points at this machine (localhost / 127.0.0.1 / ::1), where no key is needed.</summary>
    public static bool IsLocalOnly(BackupProvider backup)
    {
        var hosts = new[] { backup.TranscriptionBaseUrl, backup.ChatBaseUrl }
            .Where(u => u.Trim().Length != 0)
            .Select(u => Uri.TryCreate(u.Trim(), UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : null)
            .ToList();
        return hosts.Count != 0 && hosts.All(h => h is "localhost" or "127.0.0.1" or "[::1]" or "::1");
    }

    /// <summary>
    /// The enabled backups that may actually be used, in order, with their display index. Enforces the
    /// "different service" rule at run time too, so a backup that collides with the main provider (for
    /// example after Setup changed the main URL) or with an earlier backup is skipped, never used.
    /// </summary>
    public static IReadOnlyList<(BackupProvider Backup, int Index)> UsableBackups(AppSettings settings)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var url in new[] { settings.ApiBaseUrl, settings.TranscriptionApiUrl })
        {
            if (ServiceOf(url) is { } service) taken.Add(service);
        }

        var result = new List<(BackupProvider, int)>();
        for (var i = 0; i < settings.BackupProviders.Count; i++)
        {
            var backup = settings.BackupProviders[i];
            if (!backup.Enabled) continue;
            var services = new[] { backup.HandlesTranscription ? backup.TranscriptionBaseUrl : "", backup.HandlesChat ? backup.ChatBaseUrl : "" }
                .Select(ServiceOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (services.Count == 0 || services.Overlaps(taken)) continue;
            taken.UnionWith(services);
            result.Add((backup, i));
        }

        return result;
    }

    /// <summary>Cooldown key for one provider + model, kept separate from the primary's per-model keys.</summary>
    public static string CooldownKey(string kind, string baseUrl, string model) =>
        $"provider:{kind}:{ServiceOf(baseUrl) ?? baseUrl.Trim().ToLowerInvariant()}/{model.Trim()}";

    /// <summary>Cooldown scope for a backup's chat models (see PostProcessingService's cooldownScope).</summary>
    public static string ChatCooldownScope(string baseUrl) => $"provider:chat:{ServiceOf(baseUrl) ?? baseUrl.Trim().ToLowerInvariant()}/";
}
