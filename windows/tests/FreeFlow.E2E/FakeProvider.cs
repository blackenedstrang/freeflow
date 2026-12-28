using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace FreeFlow.E2E;

/// <summary>A local stand-in for an OpenAI-compatible provider. Returns fixed synthetic answers.</summary>
internal sealed class FakeProvider : IDisposable
{
    public const string ApiKey = "synthetic-e2e-key";
    public const string Transcript = "synthetic dictation for the end to end test";
    public const string CleanedText = "Synthetic text from FreeFlow.";

    private readonly HttpListener _listener = new();
    private readonly Thread _thread;
    private int _transcriptions;
    private int _chats;
    private int _badAuth;
    private int _contexts;

    public FakeProvider()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _thread = new Thread(Serve) { IsBackground = true, Name = "fake provider" };
        _thread.Start();
    }

    public int Port { get; }
    public string BaseUrl => $"http://localhost:{Port}/v1";
    public int Transcriptions => Volatile.Read(ref _transcriptions);
    public int Chats => Volatile.Read(ref _chats);
    public int BadAuth => Volatile.Read(ref _badAuth);
    public int ContextRequests => Volatile.Read(ref _contexts);

    /// <summary>When true, every API call answers HTTP 429 (to exercise backup-provider failover).</summary>
    public bool RateLimitEverything { get; set; }

    private void Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = _listener.GetContext();
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                Handle(context);
            }
            catch (Exception ex)
            {
                Console.WriteLine("fake provider error: " + ex.Message);
                context.Response.StatusCode = 500;
                context.Response.Close();
            }
        }
    }

    private void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        string body;
        using (var reader = new StreamReader(request.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
        if (request.Headers["Authorization"] != "Bearer " + ApiKey)
        {
            Interlocked.Increment(ref _badAuth);
            Reply(context, 401, new JsonObject { ["error"] = new JsonObject { ["message"] = "bad key" } });
            return;
        }

        var path = request.Url!.AbsolutePath;
        if (RateLimitEverything && path != "/v1/models")
        {
            context.Response.Headers["retry-after"] = "60";
            Reply(context, 429, new JsonObject { ["error"] = new JsonObject { ["message"] = "synthetic rate limit" } });
            return;
        }

        switch (path)
        {
            case "/v1/models":
                Reply(context, 200, new JsonObject { ["data"] = new JsonArray() });
                break;
            case "/v1/audio/transcriptions":
                Interlocked.Increment(ref _transcriptions);
                Reply(context, 200, new JsonObject { ["text"] = Transcript });
                break;
            case "/v1/chat/completions":
                var isContext = body.Contains("infer current activity", StringComparison.Ordinal)
                    || body.Contains("infer the user's current activity", StringComparison.Ordinal);
                if (isContext) Interlocked.Increment(ref _contexts);
                else Interlocked.Increment(ref _chats);
                var content = isContext ? "The user is editing a synthetic note. They are dictating text." : CleanedText;
                Reply(context, 200, new JsonObject
                {
                    ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = content } }),
                });
                break;
            default:
                Reply(context, 404, new JsonObject());
                break;
        }
    }

    private static void Reply(HttpListenerContext context, int status, JsonNode body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.OutputStream.Write(bytes);
        context.Response.Close();
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
    }
}
