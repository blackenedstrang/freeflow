using System.Text;

namespace FreeFlow.Core.Services;

public sealed class TranscriptionException : Exception
{
    public TranscriptionException(string message) : base(message) { }
    public TranscriptionException(string message, Exception inner) : base(message, inner) { }

    /// <summary>True for HTTP 429 (rate limit or quota exceeded); failover may try another provider.</summary>
    public bool IsRateLimited { get; private init; }

    /// <summary>How long the provider asked us to wait (from its rate-limit headers).</summary>
    public double RetryAfterSeconds { get; private init; }

    public bool IsDailyLimit { get; private init; }

    public static TranscriptionException RateLimited(string message, double retryAfterSeconds, bool isDaily) =>
        new("Submission failed: " + message) { IsRateLimited = true, RetryAfterSeconds = retryAfterSeconds, IsDailyLimit = isDaily };

    public static TranscriptionException InvalidBaseUrl(string message) => new("Invalid provider URL: " + message);
    public static TranscriptionException SubmissionFailed(string message) => new("Submission failed: " + message);
    public static TranscriptionException TimedOut(double seconds) => new($"Transcription timed out after {(int)seconds}s");
    public static TranscriptionException PollFailed(string message) => new("Polling failed: " + message);
}

public static class ProviderUrls
{
    public const string DefaultBaseUrl = "https://api.groq.com/openai/v1";

    /// <summary>Validates and normalizes an OpenAI-compatible base URL (http/https, host required, no trailing slash).</summary>
    public static Uri NormalizedBaseUrl(string baseUrl)
    {
        var trimmed = baseUrl.Trim();
        if (trimmed.Length == 0) throw TranscriptionException.InvalidBaseUrl("Provider URL is empty.");
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) throw TranscriptionException.InvalidBaseUrl("Provider URL is malformed.");
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https")) throw TranscriptionException.InvalidBaseUrl("Provider URL must use http or https.");
        if (string.IsNullOrEmpty(uri.Host)) throw TranscriptionException.InvalidBaseUrl("Provider URL must include a host.");
        var builder = new UriBuilder(uri) { Scheme = scheme };
        var path = builder.Path;
        builder.Path = path == "/" ? "" : path.TrimEnd('/');
        return builder.Uri;
    }

    /// <summary>Appends path segments to a normalized base URL without dropping its own path.</summary>
    public static Uri Append(Uri baseUrl, params string[] segments)
    {
        var builder = new UriBuilder(baseUrl);
        var path = builder.Path.TrimEnd('/');
        foreach (var segment in segments) path += "/" + Uri.EscapeDataString(segment);
        builder.Path = path;
        return builder.Uri;
    }

    /// <summary>Chat completions endpoint for a configured base URL.</summary>
    public static Uri ChatCompletions(string baseUrl) => Append(NormalizedBaseUrl(baseUrl), "chat", "completions");
}

/// <summary>OpenAI-compatible /audio/transcriptions client. Port of Sources/TranscriptionService.swift.</summary>
public sealed class TranscriptionService : ITranscriber
{
    private static readonly HashSet<string> ModelsSupportingVerboseJson = new(StringComparer.Ordinal)
    {
        "whisper-1",
        "whisper-large-v3",
        "whisper-large-v3-turbo",
    };

    private readonly string _apiKey;
    private readonly Uri _baseUrl;
    private readonly string _model;
    private readonly string? _language;
    private readonly double _timeoutSeconds;
    private readonly LlmTransport _transport;

    public TranscriptionService(
        string apiKey,
        string baseUrl = ProviderUrls.DefaultBaseUrl,
        string transcriptionModel = "whisper-large-v3",
        string? language = null,
        double timeoutSeconds = 20,
        LlmTransport? transport = null)
    {
        _apiKey = apiKey;
        _baseUrl = ProviderUrls.NormalizedBaseUrl(baseUrl);
        var model = transcriptionModel.Trim();
        _model = model.Length == 0 ? "whisper-large-v3" : model;
        var lang = language?.Trim();
        _language = string.IsNullOrEmpty(lang) ? null : lang;
        _timeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 20;
        _transport = transport ?? LlmApiTransport.SendAsync;
    }

    public static string ResponseFormat(string model) =>
        ModelsSupportingVerboseJson.Contains(model.Trim().ToLowerInvariant()) ? "verbose_json" : "json";

    /// <summary>Validates an API key by hitting GET {base}/models.</summary>
    public static async Task<bool> ValidateApiKeyAsync(string key, string baseUrl, LlmTransport? transport = null, CancellationToken cancellationToken = default)
    {
        var trimmed = key.Trim();
        if (trimmed.Length == 0) return false;
        Uri normalized;
        try
        {
            normalized = ProviderUrls.NormalizedBaseUrl(baseUrl);
        }
        catch (TranscriptionException)
        {
            return false;
        }

        var request = new LlmRequest
        {
            Url = ProviderUrls.Append(normalized, "models"),
            Method = HttpMethod.Get,
            Timeout = TimeSpan.FromSeconds(10),
        };
        request.Headers["Authorization"] = "Bearer " + trimmed;
        try
        {
            var response = await (transport ?? LlmApiTransport.SendAsync)(request, cancellationToken).ConfigureAwait(false);
            return response.StatusCode == 200;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<string> TranscribeAsync(byte[] audioData, string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var boundary = Guid.NewGuid().ToString("D").ToUpperInvariant();
        var body = MakeMultipartBody(audioData, fileName, _model, ResponseFormat(_model), _language, boundary);
        var request = new LlmRequest
        {
            Url = ProviderUrls.Append(_baseUrl, "audio", "transcriptions"),
            RawBody = body,
            RawContentType = "multipart/form-data; boundary=" + boundary,
            Timeout = TimeSpan.FromSeconds(_timeoutSeconds),
        };
        request.Headers["Authorization"] = "Bearer " + _apiKey;

        LlmResponse response;
        try
        {
            response = await _transport(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderTimeoutException)
        {
            throw TranscriptionException.TimedOut(_timeoutSeconds);
        }

        if (response.StatusCode == 429)
        {
            var cooldown = LlmCooldownManager.RateLimitCooldown(response.Header);
            throw TranscriptionException.RateLimited(FriendlyHttpMessage(429, _baseUrl.Host), cooldown.Seconds, cooldown.IsDaily);
        }

        if (response.StatusCode != 200)
        {
            throw TranscriptionException.SubmissionFailed(FriendlyHttpMessage(response.StatusCode, _baseUrl.Host));
        }

        try
        {
            return TranscriptionResponseParser.Parse(response.Body);
        }
        catch (TranscriptionResponseParsingException)
        {
            throw TranscriptionException.PollFailed("Invalid response");
        }
    }

    internal static string AudioContentType(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".wav", StringComparison.Ordinal)) return "audio/wav";
        if (lower.EndsWith(".mp3", StringComparison.Ordinal)) return "audio/mpeg";
        return "audio/mp4";
    }

    internal static byte[] MakeMultipartBody(byte[] audio, string fileName, string model, string responseFormat, string? language, string boundary)
    {
        using var stream = new MemoryStream(audio.Length + 1024);
        void Append(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            stream.Write(bytes, 0, bytes.Length);
        }

        // Quotes and line breaks would break the multipart framing; file names are app-generated anyway.
        var safeFileName = new string(fileName.Where(c => c is not ('"' or '\r' or '\n' or '\\')).ToArray());
        Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\n{model}\r\n");
        Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"response_format\"\r\n\r\n{responseFormat}\r\n");
        if (!string.IsNullOrEmpty(language))
        {
            Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"language\"\r\n\r\n{language}\r\n");
        }

        Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{safeFileName}\"\r\n");
        Append($"Content-Type: {AudioContentType(safeFileName)}\r\n\r\n");
        stream.Write(audio, 0, audio.Length);
        Append($"\r\n--{boundary}--\r\n");
        return stream.ToArray();
    }

    /// <summary>One-line user-readable message for a non-200 status.</summary>
    public static string FriendlyHttpMessage(int status, string? host)
    {
        var provider = string.IsNullOrEmpty(host) ? "the provider" : host;
        return status switch
        {
            401 => $"Invalid API key for {provider}. Open Settings to fix it.",
            403 => $"Key lacks permission for this endpoint at {provider} (HTTP 403). Check the key's scopes.",
            404 => $"Endpoint not found at {provider} (HTTP 404). Base URL is likely wrong for this provider.",
            413 => $"Audio file too large for {provider} (HTTP 413). Try a shorter recording.",
            400 => "Provider rejected the request (HTTP 400). Check your model name and Base URL in Settings.",
            429 => $"Rate limit reached at {provider} (HTTP 429). Wait a moment and try again.",
            >= 500 and < 600 => $"Provider error at {provider} (HTTP {status}). Try again in a moment.",
            _ => $"Request failed at {provider} (HTTP {status}).",
        };
    }
}

public sealed record ValidatedApiConfiguration(string ApiKey, string BaseUrl, string TranscriptionApiUrl, string TranscriptionApiKey);

/// <summary>Port of APIConfigurationSaveFlow: validates both endpoints before applying.</summary>
public static class ApiConfigurationSaveFlow
{
    public static async Task<ValidatedApiConfiguration?> ValidateAsync(
        string apiKey,
        string baseUrl,
        string transcriptionApiUrl,
        string transcriptionApiKey,
        Func<string, string, Task<bool>>? validator = null)
    {
        validator ??= (key, url) => TranscriptionService.ValidateApiKeyAsync(key, url);
        var key = apiKey.Trim();
        var trimmedBase = baseUrl.Trim();
        var resolvedBase = trimmedBase.Length == 0 ? ProviderUrls.DefaultBaseUrl : trimmedBase;
        var trimmedTranscriptionUrl = transcriptionApiUrl.Trim();
        var trimmedTranscriptionKey = transcriptionApiKey.Trim();
        var effectiveUrl = trimmedTranscriptionUrl.Length == 0 ? resolvedBase : trimmedTranscriptionUrl;
        var effectiveKey = trimmedTranscriptionKey.Length == 0 ? key : trimmedTranscriptionKey;
        if (!await validator(key, resolvedBase).ConfigureAwait(false)) return null;
        if ((effectiveUrl != resolvedBase || effectiveKey != key) && !await validator(effectiveKey, effectiveUrl).ConfigureAwait(false))
        {
            return null;
        }

        return new ValidatedApiConfiguration(key, resolvedBase, trimmedTranscriptionUrl, trimmedTranscriptionKey);
    }
}
