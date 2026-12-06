namespace FreeFlow.Core;

public enum ContextInferenceFailureKind
{
    HttpStatus,
    InvalidResponse,
    EmptySummary,
    Timeout,
    Network,
    MissingApiKey,
}

/// <summary>
/// Safe diagnostics for the local run history. Never include provider response
/// bodies, request URLs, keys, or captured user content. Port of ContextInferenceFailure.swift.
/// </summary>
public sealed record ContextInferenceFailure(ContextInferenceFailureKind Kind, int Status = 0)
{
    public static ContextInferenceFailure Http(int status) => new(ContextInferenceFailureKind.HttpStatus, status);

    public string Summary
    {
        get
        {
            var reason = Kind switch
            {
                ContextInferenceFailureKind.HttpStatus => Status switch
                {
                    401 or 403 => $"Provider rejected authentication (HTTP {Status}). Check your API key and permissions in Settings.",
                    404 => "The context model or endpoint is unavailable (HTTP 404). Check the Context Model and API Base URL in Settings.",
                    429 => "Provider rate limit reached (HTTP 429). Wait before retrying or reduce context usage.",
                    >= 500 and <= 599 => $"Provider service error (HTTP {Status}). Try again later.",
                    _ => $"Provider rejected the context request (HTTP {Status}). Check your context model and provider settings.",
                },
                ContextInferenceFailureKind.InvalidResponse => "Provider returned an invalid response. Try again or select another context model.",
                ContextInferenceFailureKind.EmptySummary => "Provider returned no usable summary. Try again or select another context model.",
                ContextInferenceFailureKind.Timeout => "Provider request timed out. Try again or select a faster context model.",
                ContextInferenceFailureKind.Network => "Could not reach the context provider. Check your connection and API Base URL.",
                ContextInferenceFailureKind.MissingApiKey => "No API key is configured. Add an API key in Settings.",
                _ => "Unknown failure.",
            };
            return "Context summary failed: " + reason;
        }
    }

    public static bool IsFailureSummary(string summary)
    {
        var value = summary.Trim();
        return value.StartsWith("Context summary failed:", StringComparison.Ordinal)
            || value.StartsWith("Could not reliably infer a two-sentence summary", StringComparison.Ordinal)
            || value.StartsWith("Could not refresh app context at stop time;", StringComparison.Ordinal)
            || value == "You are dictating in an unrecognized context."
            || value == "Active window context disabled.";
    }

    public static string PromptSection(string summary)
    {
        var usable = UsableSummary(summary).Trim();
        return usable.Length == 0 ? "" : $"CONTEXT: \"{usable}\"\n";
    }

    public static string UsableSummary(string summary) => IsFailureSummary(summary) ? "" : summary;
}
