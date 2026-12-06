using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace FreeFlow.Core.Services;

/// <summary>A provider request. Bodies are either JSON or raw bytes (multipart uploads).</summary>
public sealed class LlmRequest
{
    public required Uri Url { get; init; }
    public HttpMethod Method { get; init; } = HttpMethod.Post;
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public JsonObject? JsonBody { get; set; }
    public byte[]? RawBody { get; init; }
    public string? RawContentType { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);

    public LlmRequest WithJsonBody(JsonObject body) => new()
    {
        Url = Url,
        Method = Method,
        Headers = new Dictionary<string, string>(Headers, StringComparer.OrdinalIgnoreCase),
        JsonBody = body,
        RawBody = RawBody,
        RawContentType = RawContentType,
        Timeout = Timeout,
    };
}

public sealed class LlmResponse
{
    public LlmResponse(int statusCode, byte[] body, IReadOnlyDictionary<string, string>? headers = null)
    {
        StatusCode = statusCode;
        Body = body;
        Headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public int StatusCode { get; }
    public byte[] Body { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public string BodyText => Encoding.UTF8.GetString(Body);
}

/// <summary>Raised when a provider request exceeds its configured timeout.</summary>
public sealed class ProviderTimeoutException : Exception
{
    public ProviderTimeoutException(TimeSpan timeout) : base($"Request timed out after {(int)timeout.TotalSeconds}s")
    {
        Timeout = timeout;
    }

    public TimeSpan Timeout { get; }
}

/// <summary>Raised when the provider cannot be reached (DNS, TLS, connection reset).</summary>
public sealed class ProviderNetworkException : Exception
{
    public ProviderNetworkException(string message, Exception inner) : base(message, inner) { }
}

public delegate Task<LlmResponse> LlmTransport(LlmRequest request, CancellationToken cancellationToken);

/// <summary>
/// HTTP transport for OpenAI-compatible providers. Port of Sources/LLMAPITransport.swift.
/// Responses are never cached and cookies are never stored.
/// </summary>
public static class LlmApiTransport
{
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            // Recycle pooled connections quickly so one bad connection cannot poison later requests.
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            // Per-request timeouts are enforced with cancellation tokens.
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FreeFlow-Windows/1.0");
        return client;
    }

    /// <summary>Default transport: sends the request once over HTTP.</summary>
    public static async Task<LlmResponse> SendAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(request.Method, request.Url);
        foreach (var (name, value) in request.Headers)
        {
            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
            message.Headers.TryAddWithoutValidation(name, value);
        }

        if (request.JsonBody is not null)
        {
            message.Content = new StringContent(request.JsonBody.ToJsonString(), Encoding.UTF8);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        else if (request.RawBody is not null)
        {
            message.Content = new ByteArrayContent(request.RawBody);
            if (request.RawContentType is not null)
            {
                message.Content.Headers.TryAddWithoutValidation("Content-Type", request.RawContentType);
            }
        }

        var timeout = request.Timeout > TimeSpan.Zero ? request.Timeout : TimeSpan.FromSeconds(60);
        using var timeoutSource = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        try
        {
            using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseContentRead, linked.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers) headers[header.Key] = string.Join(",", header.Value);
            foreach (var header in response.Content.Headers) headers[header.Key] = string.Join(",", header.Value);
            return new LlmResponse((int)response.StatusCode, body, headers);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ProviderTimeoutException(timeout);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderNetworkException("Could not reach the provider.", ex);
        }
    }

    /// <summary>
    /// Sends a chat-completions request, dropping "temperature" up front when the
    /// endpoint is known not to support it and retrying once without it when the
    /// provider rejects the parameter.
    /// </summary>
    public static async Task<LlmResponse> SendWithTemperatureFallbackAsync(
        LlmRequest request,
        TemperatureCapabilityCache cache,
        LlmTransport transport,
        CancellationToken cancellationToken)
    {
        var observation = cache.BeginObservation(request);
        var outgoing = observation.Capability == TemperatureCapability.Unsupported
            ? RequestWithoutTemperature(request) ?? request
            : request;
        var result = await transport(outgoing, cancellationToken).ConfigureAwait(false);
        if (result.StatusCode == 200 && IsValidCompletionResponse(result.Body) && PayloadHasTemperature(outgoing))
        {
            cache.Record(TemperatureCapability.Supported, outgoing, observation);
        }

        if (observation.Capability == TemperatureCapability.Unsupported || result.StatusCode != 400)
        {
            return result;
        }

        var retry = RequestWithoutUnsupportedTemperature(outgoing, result.Body);
        if (retry is null) return result;
        cache.Record(TemperatureCapability.Unsupported, outgoing, observation);
        return await transport(retry, cancellationToken).ConfigureAwait(false);
    }

    private static bool PayloadHasTemperature(LlmRequest request) => request.JsonBody?.ContainsKey("temperature") == true;

    private static bool IsValidCompletionResponse(byte[] data)
    {
        try
        {
            if (JsonNode.Parse(data) is not JsonObject json) return false;
            if (json["choices"] is not JsonArray choices || choices.Count == 0) return false;
            if (choices[0]?["message"] is not JsonObject message) return false;
            return message.ContainsKey("content") || message.ContainsKey("reasoning");
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    internal static LlmRequest? RequestWithoutTemperature(LlmRequest request)
    {
        if (request.JsonBody is null || !request.JsonBody.ContainsKey("temperature")) return null;
        var copy = (JsonObject)request.JsonBody.DeepClone();
        copy.Remove("temperature");
        return request.WithJsonBody(copy);
    }

    internal static LlmRequest? RequestWithoutUnsupportedTemperature(LlmRequest request, byte[] errorData)
    {
        if (request.JsonBody is null) return null;
        JsonObject? details;
        try
        {
            details = (JsonNode.Parse(errorData) as JsonObject)?["error"] as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        if (details is null) return null;
        var code = (StringValue(details["code"]) ?? "").ToLowerInvariant();
        var param = (StringValue(details["param"]) ?? "").ToLowerInvariant();
        var message = (StringValue(details["message"]) ?? "").ToLowerInvariant();
        var unsupportedCode = code is "unsupported_parameter" or "unsupported_value";
        var unsupportedMessage = message.Contains("unsupported", StringComparison.Ordinal)
            || message.Contains("not supported", StringComparison.Ordinal)
            || message.Contains("does not support", StringComparison.Ordinal);
        if (!(unsupportedCode && param == "temperature" && unsupportedMessage)) return null;
        return RequestWithoutTemperature(request);
    }

    internal static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
