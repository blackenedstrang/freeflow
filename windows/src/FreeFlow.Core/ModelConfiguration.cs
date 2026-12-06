using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FreeFlow.Core;

public sealed record ModelConfig(
    int? MaxCompletionTokens,
    string? ReasoningEffort,
    bool? IncludeReasoning,
    bool ShouldStripThinkTags);

/// <summary>Per-model request options. Port of Sources/ModelConfiguration.swift.</summary>
public static class ModelConfiguration
{
    public static readonly IReadOnlyList<string> LlmModels =
    [
        "openai/gpt-oss-20b",
        "openai/gpt-oss-120b",
        "openai/gpt-oss-safeguard-20b",
        "qwen/qwen3.8-27b",
    ];

    /// <summary>Models that accept image input; the context model must support vision for screenshots.</summary>
    public static readonly IReadOnlyList<string> VisionModels = ["qwen/qwen3.8-27b"];

    public static readonly IReadOnlyList<string> TranscriptionModels =
    [
        "whisper-large-v3",
        "whisper-large-v3-turbo",
    ];

    private static readonly ModelConfig Generic = new(null, null, null, false);

    public static JsonObject NonContentRequestOptions(
        string model,
        double temperature,
        string? defaultModel = null,
        string? defaultReasoningEffort = null,
        int? defaultMaxCompletionTokens = null)
    {
        var options = new JsonObject { ["model"] = model, ["temperature"] = temperature };
        var config = ConfigFor(model);
        if (config.MaxCompletionTokens is { } maxTokens)
        {
            options["max_completion_tokens"] = maxTokens;
        }
        else if (model == defaultModel && defaultMaxCompletionTokens is { } defaultMax)
        {
            options["max_completion_tokens"] = defaultMax;
        }

        if (config.ReasoningEffort is { } effort)
        {
            options["reasoning_effort"] = effort;
        }
        else if (model == defaultModel && defaultReasoningEffort is { } defaultEffort)
        {
            options["reasoning_effort"] = defaultEffort;
        }

        if (config.IncludeReasoning is { } include)
        {
            options["include_reasoning"] = include;
        }
        else if (model == defaultModel)
        {
            options["include_reasoning"] = false;
        }

        return options;
    }

    /// <summary>Only migrate retired IDs on Groq's own endpoint.</summary>
    public static string? MigrateGroqSelection(string? stored, string baseUrl)
    {
        if (stored is null) return null;
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)) return stored;
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)) return stored;
        if (!string.Equals(uri.Host, "api.groq.com", StringComparison.OrdinalIgnoreCase)) return stored;
        if (uri.AbsolutePath.Trim('/') != "openai/v1") return stored;
        var model = stored.Trim().ToLowerInvariant();
        return model is "qwen/qwen3.6-27b" or "qwen3.6-27b" ? "qwen/qwen3.8-27b" : stored;
    }

    public static ModelConfig ConfigFor(string model)
    {
        var clean = model.Trim().ToLowerInvariant();
        clean = clean switch
        {
            "qwen3-32b" => "qwen/qwen3-32b",
            "qwen3.6-27b" => "qwen/qwen3.6-27b",
            "qwen3.8-27b" => "qwen/qwen3.8-27b",
            "gpt-oss-20b" => "openai/gpt-oss-20b",
            "gpt-oss-120b" => "openai/gpt-oss-120b",
            "gpt-oss-safeguard-20b" => "openai/gpt-oss-safeguard-20b",
            _ => clean,
        };

        return clean switch
        {
            "openai/gpt-oss-20b" => new ModelConfig(4096, "low", false, false),
            "qwen/qwen3-32b" => new ModelConfig(null, null, null, true),
            "qwen/qwen3.8-27b" or "qwen/qwen3.6-27b" => new ModelConfig(null, "none", false, true),
            _ => Generic,
        };
    }

    private static readonly Regex ClosedThink = new(@"^(?:\s*<think>[\s\S]*?</think>)+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex OpenThink = new(@"^\s*<think>[\s\S]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Removes leading &lt;think&gt; blocks, including an unclosed one.</summary>
    public static string StripThinkTags(string text)
    {
        var cleaned = ClosedThink.Replace(text, "");
        cleaned = OpenThink.Replace(cleaned, "");
        return cleaned.Trim();
    }
}
