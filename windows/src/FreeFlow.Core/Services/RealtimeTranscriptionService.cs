using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace FreeFlow.Core.Services;

public sealed class RealtimeTranscriptionException : Exception
{
    public RealtimeTranscriptionException(string message) : base(message) { }
}

/// <summary>
/// Streams 24 kHz PCM16 audio to an OpenAI-compatible /v1/realtime WebSocket while recording.
/// Port of Sources/RealtimeTranscriptionService.swift. Any failure falls back to file upload.
/// </summary>
public sealed class RealtimeTranscriptionService : IDisposable
{
    public sealed record Configuration(string BaseUrl, string ApiKey, string Model, string? Language);

    private readonly Configuration _config;
    private readonly Lock _lock = new();
    private readonly Channel<string> _outgoing = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _lifetime = new();
    private ClientWebSocket? _socket;
    private string _finalText = "";
    private string _partialText = "";
    private TaskCompletionSource<string>? _finalCompletion;
    private bool _commitSent;
    private bool _closed;
    private Exception? _terminalError;
    private int _serverEventCount;
    private int? _commitEventCount;
    private bool _postCommitCompleted;

    public RealtimeTranscriptionService(Configuration config)
    {
        _config = config;
    }

    /// <summary>Raised (on a worker thread) with the running partial transcript.</summary>
    public event Action<string>? PartialUpdate;

    public void Start()
    {
        var url = DeriveWebSocketUrl(_config.BaseUrl) ?? throw new RealtimeTranscriptionException($"Cannot derive a WebSocket URL from {_config.BaseUrl}");
        var socket = new ClientWebSocket();
        if (_config.ApiKey.Length != 0) socket.Options.SetRequestHeader("Authorization", "Bearer " + _config.ApiKey);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        lock (_lock) _socket = socket;
        Enqueue(SessionUpdate());
        _ = Task.Run(() => RunAsync(socket, url));
    }

    public void AppendPcm16(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        lock (_lock)
        {
            if (_closed || _socket is null) return;
        }

        var message = new JsonObject { ["type"] = "input_audio_buffer.append", ["audio"] = Convert.ToBase64String(data) };
        Enqueue(message);
    }

    /// <param name="timeout">How long to wait for the final transcript; on expiry a RealtimeTranscriptionException lets callers fall back.</param>
    public async Task<string> CommitAndAwaitFinalAsync(CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        TaskCompletionSource<string> completion;
        lock (_lock)
        {
            if (_socket is null) throw new RealtimeTranscriptionException("Realtime transcription socket is not connected");
            if (!_commitSent)
            {
                _commitSent = true;
                _commitEventCount = _serverEventCount;
                _postCommitCompleted = false;
                _outgoing.Writer.TryWrite(new JsonObject { ["type"] = "input_audio_buffer.commit" }.ToJsonString());
            }

            if (_terminalError is not null) throw _terminalError;
            if (_closed) throw new RealtimeTranscriptionException("Realtime socket closed before emitting the final transcript");
            if (ReadyCommittedTranscriptLocked() is { } ready)
            {
                _closed = true;
                CloseSocketLocked();
                return ready;
            }

            completion = _finalCompletion ??= new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        await using var registration = cancellationToken.Register(Cancel).ConfigureAwait(false);
        if (timeout is not { } limit || limit <= TimeSpan.Zero) return await completion.Task.ConfigureAwait(false);
        try
        {
            return await completion.Task.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Cancel();
            throw new RealtimeTranscriptionException("Realtime transcription timed out waiting for the final transcript");
        }
    }

    public void Cancel()
    {
        lock (_lock)
        {
            if (!_closed)
            {
                _closed = true;
                _finalCompletion?.TrySetCanceled();
                _finalCompletion = null;
            }

            CloseSocketLocked();
        }
    }

    public void Dispose()
    {
        Cancel();
        _lifetime.Dispose();
    }

    private void CloseSocketLocked()
    {
        _outgoing.Writer.TryComplete();
        try
        {
            _lifetime.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Enqueue(JsonObject payload) => _outgoing.Writer.TryWrite(payload.ToJsonString());

    private async Task RunAsync(ClientWebSocket socket, Uri url)
    {
        var token = _lifetime.Token;
        try
        {
            await socket.ConnectAsync(url, token).ConfigureAwait(false);
            var sender = SendLoopAsync(socket, token);
            await ReceiveLoopAsync(socket, token).ConfigureAwait(false);
            await sender.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Treated as a close; callers fall back to file transcription.
        }
        finally
        {
            FinishWithClose();
            socket.Dispose();
        }
    }

    private async Task SendLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        try
        {
            await foreach (var text in _outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return;
            message.Write(buffer, 0, result.Count);
            if (message.Length > 8 * 1024 * 1024) return; // Defensive cap on a single server event.
            if (!result.EndOfMessage) continue;
            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            HandleServerEvent(text);
        }
    }

    private void FinishWithClose()
    {
        lock (_lock)
        {
            _closed = true;
            if (_finalCompletion is { } completion)
            {
                _finalCompletion = null;
                if (_postCommitCompleted) completion.TrySetResult(_finalText);
                else completion.TrySetException(new RealtimeTranscriptionException("Realtime socket closed before emitting the final transcript"));
            }
        }
    }

    internal void HandleServerEvent(string text)
    {
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        var eventType = LlmApiTransport.StringValue(json?["type"]);
        if (json is null || eventType is null) return;
        string? snapshot = null;
        lock (_lock)
        {
            _serverEventCount++;
            switch (eventType)
            {
                case "conversation.item.input_audio_transcription.delta":
                    if (LlmApiTransport.StringValue(json["delta"]) is { Length: > 0 } delta)
                    {
                        _partialText += delta;
                        snapshot = _finalText + _partialText;
                    }

                    break;
                case "conversation.item.input_audio_transcription.completed":
                    if (_commitEventCount is { } commitCount && _serverEventCount > commitCount) _postCommitCompleted = true;
                    if (LlmApiTransport.StringValue(json["transcript"]) is { } transcript)
                    {
                        var trimmed = transcript.Trim();
                        if (trimmed.Length != 0)
                        {
                            if (_finalText.Length != 0) _finalText += " ";
                            _finalText += trimmed;
                        }

                        _partialText = "";
                        snapshot = _finalText;
                    }

                    break;
                case "error":
                    var error = json["error"] as JsonObject;
                    var code = LlmApiTransport.StringValue(error?["code"]) ?? "unknown";
                    var msg = LlmApiTransport.StringValue(error?["message"]) ?? "unknown realtime error";
                    _terminalError = new RealtimeTranscriptionException($"Realtime server error [{code}]: {msg}");
                    _closed = true;
                    _finalCompletion?.TrySetException(_terminalError);
                    _finalCompletion = null;
                    CloseSocketLocked();
                    return;
            }

            if (_finalCompletion is { } completion && ReadyCommittedTranscriptLocked() is { } ready)
            {
                _finalCompletion = null;
                _closed = true;
                CloseSocketLocked();
                completion.TrySetResult(ready);
            }
        }

        if (snapshot is not null) PartialUpdate?.Invoke(snapshot);
    }

    private string? ReadyCommittedTranscriptLocked() =>
        _commitSent && _partialText.Length == 0 && _postCommitCompleted ? _finalText : null;

    private JsonObject SessionUpdate()
    {
        var transcription = new JsonObject();
        var model = _config.Model.Trim();
        if (model.Length != 0) transcription["model"] = model;
        if (!string.IsNullOrEmpty(_config.Language)) transcription["language"] = _config.Language;
        return new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["type"] = "transcription",
                ["audio"] = new JsonObject
                {
                    ["input"] = new JsonObject
                    {
                        ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 },
                        ["transcription"] = transcription,
                        ["turn_detection"] = null,
                    },
                },
            },
        };
    }

    /// <summary>https://host[/prefix] → wss://host[/prefix]/realtime (reusing a trailing /v1).</summary>
    public static Uri? DeriveWebSocketUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri)) return null;
        string? scheme = uri.Scheme.ToLowerInvariant() switch
        {
            "http" or "ws" => "ws",
            "https" or "wss" => "wss",
            _ => null,
        };
        if (scheme is null) return null;
        var builder = new UriBuilder(uri) { Scheme = scheme };
        if (uri.IsDefaultPort) builder.Port = -1;
        var path = builder.Path;
        if (path.EndsWith('/')) path = path[..^1];
        path += path.EndsWith("/v1", StringComparison.Ordinal) ? "/realtime" : "/v1/realtime";
        builder.Path = path;
        var query = builder.Query.TrimStart('?');
        if (!query.Split('&').Any(p => p == "intent" || p.StartsWith("intent=", StringComparison.Ordinal)))
        {
            query = query.Length == 0 ? "intent=transcription" : query + "&intent=transcription";
        }

        builder.Query = query;
        return builder.Uri;
    }
}
