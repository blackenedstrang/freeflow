using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreeFlow.Core.Services;

/// <summary>Context about the foreground app captured at the start of a dictation.</summary>
public sealed record DictationContext(
    string? AppName,
    string? ProcessName,
    string? WindowTitle,
    string? SelectedText,
    string CurrentActivity,
    string? ContextSystemPrompt,
    string? ContextPrompt,
    string? ScreenshotDataUrl,
    string? ScreenshotMimeType,
    string? ScreenshotError)
{
    public string ContextSummary => CurrentActivity;

    public string SummaryForPostProcessing => ContextInferenceFailure.UsableSummary(CurrentActivity);

    public string ScreenshotStatus => ScreenshotError ?? $"available ({ScreenshotMimeType ?? "image"})";

    public static DictationContext Disabled() => new(
        null, null, null, null,
        "Active window context disabled.",
        null, null, null, null,
        "Disabled in Settings");
}

/// <summary>Raw foreground-window metadata gathered by the platform layer.</summary>
public sealed record ForegroundSnapshot(
    string? AppName,
    string? ProcessName,
    string? WindowTitle,
    string? SelectedText,
    string? ScreenshotDataUrl,
    string? ScreenshotMimeType,
    string? ScreenshotError);

/// <summary>
/// Turns foreground metadata plus an optional screenshot into a two-sentence activity summary.
/// Port of the provider-facing parts of Sources/AppContextService.swift.
/// </summary>
public sealed class ContextInferenceService
{
    public const string DefaultContextModel = "qwen/qwen3.8-27b";

    private readonly string _apiKey;
    private readonly string _baseUrl;
    private readonly string _customContextPrompt;
    private readonly string _contextModel;
    private readonly double _timeoutSeconds;
    private readonly LlmTransport _transport;

    public ContextInferenceService(
        string apiKey,
        string baseUrl,
        string customContextPrompt = "",
        string contextModel = DefaultContextModel,
        double timeoutSeconds = 20,
        LlmTransport? transport = null)
    {
        _apiKey = apiKey;
        _baseUrl = baseUrl;
        _customContextPrompt = customContextPrompt;
        var model = contextModel.Trim();
        _contextModel = model.Length == 0 ? DefaultContextModel : model;
        _timeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 20;
        _transport = transport ?? LlmApiTransport.SendAsync;
    }

    public string ResolveContextPrompt()
    {
        var trimmed = _customContextPrompt.Trim();
        return trimmed.Length == 0 ? Prompts.DefaultContextPrompt : trimmed;
    }

    /// <summary>The failure from the last <see cref="InferAsync"/> call, or null if it produced a summary.</summary>
    public ContextInferenceFailure? LastFailure { get; private set; }

    public async Task<DictationContext> InferAsync(ForegroundSnapshot snapshot, CancellationToken ct)
    {
        LastFailure = null;
        var systemPrompt = ResolveContextPrompt();
        string activity;
        string? prompt = null;
        if (ct.IsCancellationRequested)
        {
            activity = new ContextInferenceFailure(ContextInferenceFailureKind.Network).Summary;
        }
        else if (_apiKey.Trim().Length == 0)
        {
            activity = new ContextInferenceFailure(ContextInferenceFailureKind.MissingApiKey).Summary;
        }
        else
        {
            var result = await InferWithAttemptsAsync(snapshot, systemPrompt, ct).ConfigureAwait(false);
            activity = result.Activity ?? result.Failure!.Summary;
            LastFailure = result.Activity is null ? result.Failure : null;
            prompt = result.Prompt;
        }

        return new DictationContext(
            snapshot.AppName,
            snapshot.ProcessName,
            snapshot.WindowTitle,
            snapshot.SelectedText,
            activity,
            systemPrompt,
            prompt,
            snapshot.ScreenshotDataUrl,
            snapshot.ScreenshotMimeType,
            snapshot.ScreenshotError);
    }

    private sealed record InferenceOutcome(string? Activity, string? Prompt, ContextInferenceFailure? Failure);

    private async Task<InferenceOutcome> InferWithAttemptsAsync(ForegroundSnapshot snapshot, string systemPrompt, CancellationToken ct)
    {
        var attempts = snapshot.ScreenshotDataUrl is not null
            ? new[] { snapshot.ScreenshotDataUrl, null }
            : new string?[] { null };
        var lastFailure = new ContextInferenceFailure(ContextInferenceFailureKind.EmptySummary);
        foreach (var screenshot in attempts)
        {
            if (ct.IsCancellationRequested) return new InferenceOutcome(null, null, new ContextInferenceFailure(ContextInferenceFailureKind.Network));
            var outcome = await InferOnceAsync(snapshot, screenshot, systemPrompt, ct).ConfigureAwait(false);
            if (outcome.Activity is not null) return outcome;
            lastFailure = outcome.Failure!;
            // Removing an image cannot repair auth, a missing model, or throttling.
            if (lastFailure.Kind == ContextInferenceFailureKind.HttpStatus && lastFailure.Status is 401 or 403 or 404 or 429)
            {
                return outcome;
            }
        }

        return new InferenceOutcome(null, null, lastFailure);
    }

    private async Task<InferenceOutcome> InferOnceAsync(ForegroundSnapshot snapshot, string? screenshotDataUrl, string systemPrompt, CancellationToken ct)
    {
        try
        {
            var metadata =
                $"App: {snapshot.AppName ?? "Unknown"}\n" +
                $"Process: {snapshot.ProcessName ?? "Unknown"}\n" +
                $"Window: {snapshot.WindowTitle ?? "Unknown"}\n" +
                $"Selected text: {snapshot.SelectedText ?? "None"}";
            var textOnlyPrompt = "Analyze the context and infer the user's current activity in exactly two sentences.\n\n" + metadata;
            JsonNode userMessage;
            string description;
            if (screenshotDataUrl is not null)
            {
                description = "[screenshot attached]\nAnalyze the screenshot plus metadata to infer current activity.\n" + metadata;
                userMessage = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "Analyze the screenshot plus metadata to infer current activity." },
                    new JsonObject { ["type"] = "text", ["text"] = metadata },
                    new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = screenshotDataUrl } });
            }
            else
            {
                description = textOnlyPrompt;
                userMessage = JsonValue.Create(textOnlyPrompt);
            }

            var fullPrompt = $"Model: {_contextModel}\n\n[System]\n{systemPrompt}\n[User]\n{description}";
            var payload = new JsonObject
            {
                ["model"] = _contextModel,
                ["temperature"] = 0.2,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = systemPrompt },
                    new JsonObject { ["role"] = "user", ["content"] = userMessage }),
            };
            foreach (var (key, value) in InferenceRequestOptions(_contextModel).ToList()) payload[key] = value?.DeepClone();

            var request = new LlmRequest
            {
                Url = ProviderUrls.ChatCompletions(_baseUrl),
                JsonBody = payload,
                Timeout = TimeSpan.FromSeconds(_timeoutSeconds),
            };
            request.Headers["Authorization"] = "Bearer " + _apiKey;
            var response = await _transport(request, ct).ConfigureAwait(false);
            return InferenceResult(response.Body, response.StatusCode, _contextModel, fullPrompt);
        }
        catch (ProviderTimeoutException)
        {
            return new InferenceOutcome(null, null, new ContextInferenceFailure(ContextInferenceFailureKind.Timeout));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new InferenceOutcome(null, null, new ContextInferenceFailure(ContextInferenceFailureKind.Network));
        }
    }

    public static JsonObject InferenceRequestOptions(string model)
    {
        // Two sentences need a small completion budget.
        var options = new JsonObject { ["max_completion_tokens"] = 512 };
        var config = ModelConfiguration.ConfigFor(model);
        if (config.ReasoningEffort is { } effort) options["reasoning_effort"] = effort;
        if (config.IncludeReasoning is { } include) options["include_reasoning"] = include;
        return options;
    }

    private static InferenceOutcome InferenceResult(byte[] data, int status, string model, string prompt)
    {
        if (status != 200) return new InferenceOutcome(null, null, ContextInferenceFailure.Http(status));
        string? content;
        try
        {
            content = LlmApiTransport.StringValue((JsonNode.Parse(data) as JsonObject)?["choices"]?[0]?["message"]?["content"]);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            content = null;
        }

        if (content is null) return new InferenceOutcome(null, null, new ContextInferenceFailure(ContextInferenceFailureKind.InvalidResponse));
        var activity = ActivitySummary(content, model);
        return activity is null
            ? new InferenceOutcome(null, null, new ContextInferenceFailure(ContextInferenceFailureKind.EmptySummary))
            : new InferenceOutcome(activity, prompt, null);
    }

    public static string? ActivitySummary(string rawContent, string model)
    {
        var content = ModelConfiguration.ConfigFor(model).ShouldStripThinkTags ? ModelConfiguration.StripThinkTags(rawContent) : rawContent;
        var cleaned = content.Trim();
        return cleaned.Length == 0 ? null : NormalizedActivitySummary(cleaned);
    }

    private static string NormalizedActivitySummary(string value)
    {
        var sentences = value.Split(['.', '。', '!', '?']).Select(s => s.Trim()).Where(s => s.Length != 0).ToList();
        return sentences.Count <= 2 ? value : string.Join(". ", sentences.Take(2)) + ".";
    }
}
