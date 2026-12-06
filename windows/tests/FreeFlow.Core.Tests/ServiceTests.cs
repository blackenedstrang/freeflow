using System.Text;
using System.Text.Json.Nodes;
using FreeFlow.Core.History;
using FreeFlow.Core.Pipeline;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;
using FreeFlow.Core.Shortcuts;

namespace FreeFlow.Core.Tests;

/// <summary>Provider-facing services exercised against an in-process fake transport (no network).</summary>
internal static class ServiceTests
{
    private sealed record Captured(string Model, string SystemPrompt, string UserPrompt, JsonObject Body);

    private sealed class FakeProvider
    {
        private readonly Lock _lock = new();
        private readonly Func<string, LlmResponse> _reply;

        public FakeProvider(Func<string, LlmResponse> reply) => _reply = reply;

        public List<Captured> Requests { get; } = [];

        public List<LlmRequest> Raw { get; } = [];

        public Task<LlmResponse> Send(LlmRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var body = request.JsonBody ?? new JsonObject();
            var messages = body["messages"] as JsonArray ?? [];
            string Content(string role) => messages.OfType<JsonObject>().FirstOrDefault(m => (string?)m["role"] == role)?["content"] switch
            {
                JsonValue v => v.ToString(),
                JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Select(p => (string?)p["text"]).Where(t => t is not null)),
                _ => "",
            };
            var model = (string?)body["model"] ?? "";
            lock (_lock)
            {
                Requests.Add(new Captured(model, Content("system"), Content("user"), body));
                Raw.Add(request);
            }

            return Task.FromResult(_reply(model));
        }
    }

    private static LlmResponse Chat(string content) =>
        new(200, Encoding.UTF8.GetBytes(new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = content } }) }.ToJsonString()));

    private static PostProcessingService Service(FakeProvider provider, bool guard = true) =>
        new("synthetic-key", "https://example.invalid/v1", new LlmCooldownManager(new InMemoryKeyValueStore()), "synthetic-primary", "synthetic-fallback", guard, 20, provider.Send);

    public static async Task TestCleanupUsesPrimaryAndAuthHeader()
    {
        var provider = new FakeProvider(_ => Chat("Synthetic cleaned text."));
        var result = await Service(provider).PostProcessAsync("synthetic transcript", "", "").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic cleaned text.");
        T.SequenceEqual(provider.Requests.Select(r => r.Model), ["synthetic-primary"]);
        T.Equal(provider.Raw[0].Headers["Authorization"], "Bearer synthetic-key");
        T.Equal(provider.Raw[0].Url.AbsoluteUri, "https://example.invalid/v1/chat/completions");
    }

    public static async Task TestFallbackModelReceivesSameDirective()
    {
        var provider = new FakeProvider(model => Chat(model == "synthetic-primary" ? "" : "Synthetic cleaned text."));
        var result = await Service(provider).PostProcessAsync("synthetic transcript", "", "", dictationLanguage: "Russian").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic cleaned text.");
        T.SequenceEqual(provider.Requests.Select(r => r.Model), ["synthetic-primary", "synthetic-fallback"]);
        T.Expect(provider.Requests.All(r => r.SystemPrompt.Contains("The dictation is primarily in Russian", StringComparison.Ordinal)), "both models get the directive");
        T.Equal(provider.Requests[0].SystemPrompt, provider.Requests[1].SystemPrompt);
    }

    public static async Task TestFallbackRefreshesContext()
    {
        var summaries = new Queue<string>(["Stale summary", ""]);
        var provider = new FakeProvider(model => Chat(model == "synthetic-primary" ? "" : "Synthetic cleaned text."));
        var result = await Service(provider).PostProcessAsync("synthetic transcript", "Stale snapshot", "", contextSummaryProvider: () => summaries.Count > 0 ? summaries.Dequeue() : "").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic cleaned text.");
        T.Expect(provider.Requests[0].UserPrompt.Contains("Stale summary", StringComparison.Ordinal), "primary uses its current summary");
        T.Expect(!provider.Requests[1].UserPrompt.Contains("Stale summary", StringComparison.Ordinal), "fallback omits invalidated context");
    }

    public static async Task TestEditModeOmitsInvalidatedContext()
    {
        var provider = new FakeProvider(_ => Chat("Synthetic transformed text."));
        var result = await Service(provider).CommandTransformAsync("Synthetic selected text.", "Shorten this.", "Stale snapshot", "", contextSummaryProvider: () => "").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic transformed text.");
        T.Equal(provider.Requests.Count, 1);
        T.Expect(!provider.Requests[0].UserPrompt.Contains("Stale snapshot", StringComparison.Ordinal), "Edit Mode omits invalidated context");
    }

    public static async Task TestRateLimitedPrimaryFallsBackAndCoolsDown()
    {
        var store = new InMemoryKeyValueStore();
        var cooldowns = new LlmCooldownManager(store);
        var provider = new FakeProvider(model => model == "synthetic-primary"
            ? new LlmResponse(429, Encoding.UTF8.GetBytes("{}"), new Dictionary<string, string> { ["retry-after"] = "30" })
            : Chat("Synthetic cleaned text."));
        var service = new PostProcessingService("synthetic-key", "https://example.invalid/v1", cooldowns, "synthetic-primary", "synthetic-fallback", true, 20, provider.Send);
        var result = await service.PostProcessAsync("synthetic transcript", "", "").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic cleaned text.");
        T.Equal(cooldowns.IsInCooldown("synthetic-primary"), true);
    }

    public static async Task TestTranscriptProcessorFallsBackToRawOnFailure()
    {
        var provider = new FakeProvider(_ => new LlmResponse(500, Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"synthetic\"}}")));
        var result = await TranscriptProcessor.ProcessAsync(
            "synthetic raw words", SessionIntent.Dictation, DictationContext.Disabled(), Service(provider), [], "", "", "", "", false, null, CancellationToken.None).ConfigureAwait(false);
        T.Equal(result.FinalTranscript, "synthetic raw words");
        T.Equal(result.Outcome.Kind, TranscriptProcessingOutcomeKind.PostProcessingFailedFallback);
        T.Expect(result.Outcome.IsRawFallback, "raw fallback is flagged");
    }

    public static async Task TestTranscriptProcessorMacroAndExactWordingSkipProvider()
    {
        var provider = new FakeProvider(_ => throw new InvalidOperationException("provider must not be called"));
        var macros = new List<VoiceMacro> { new() { Command = "synthetic macro", Payload = "Synthetic payload" } };
        var macro = await TranscriptProcessor.ProcessAsync("Synthetic macro.", SessionIntent.Dictation, DictationContext.Disabled(), Service(provider), macros, "", "", "", "", false, null, CancellationToken.None).ConfigureAwait(false);
        T.Equal(macro.FinalTranscript, "Synthetic payload");
        var exact = await TranscriptProcessor.ProcessAsync("Keep um exactly.", SessionIntent.Dictation, DictationContext.Disabled(), Service(provider), [], "", "", "", "", true, null, CancellationToken.None).ConfigureAwait(false);
        T.Equal(exact.FinalTranscript, "Keep um exactly.");
        T.Equal(provider.Requests.Count, 0);
    }

    public static async Task TestEditModeFailureKeepsSelectedText()
    {
        var provider = new FakeProvider(_ => new LlmResponse(500, Encoding.UTF8.GetBytes("{}")));
        var intent = SessionIntent.Command(CommandInvocation.Automatic, "Synthetic selection");
        var result = await TranscriptProcessor.ProcessAsync("make it shorter", intent, DictationContext.Disabled(), Service(provider), [], "", "", "", "", false, null, CancellationToken.None).ConfigureAwait(false);
        T.Equal(result.FinalTranscript, "Synthetic selection");
        T.Equal(result.Outcome.Kind, TranscriptProcessingOutcomeKind.CommandModeFailedFallback);
    }

    public static async Task TestTemperatureFallbackRetriesWithoutTemperature()
    {
        var bodies = new List<JsonObject>();
        Task<LlmResponse> Transport(LlmRequest request, CancellationToken ct)
        {
            bodies.Add((JsonObject)request.JsonBody!.DeepClone());
            if (request.JsonBody!.ContainsKey("temperature"))
            {
                return Task.FromResult(new LlmResponse(400, Encoding.UTF8.GetBytes(
                    "{\"error\":{\"code\":\"unsupported_parameter\",\"param\":\"temperature\",\"message\":\"Unsupported parameter: temperature is not supported with this model.\"}}")));
            }

            return Task.FromResult(Chat("ok"));
        }

        var cache = new TemperatureCapabilityCache(new InMemoryKeyValueStore());
        var request = new LlmRequest { Url = new Uri("https://example.invalid/v1/chat/completions"), JsonBody = new JsonObject { ["model"] = "synthetic", ["temperature"] = 0.0 } };
        var response = await LlmApiTransport.SendWithTemperatureFallbackAsync(request, cache, Transport, CancellationToken.None).ConfigureAwait(false);
        T.Equal(response.StatusCode, 200);
        T.Equal(bodies.Count, 2);
        T.Expect(!bodies[1].ContainsKey("temperature"), "retry drops temperature");
        bodies.Clear();
        await LlmApiTransport.SendWithTemperatureFallbackAsync(request, cache, Transport, CancellationToken.None).ConfigureAwait(false);
        T.Equal(bodies.Count, 1);
        T.Expect(!bodies[0].ContainsKey("temperature"), "cached capability drops temperature up front");
    }

    public static async Task TestTranscriptionRequestIsMultipartWithModelAndLanguage()
    {
        LlmRequest? captured = null;
        Task<LlmResponse> Transport(LlmRequest request, CancellationToken ct)
        {
            captured = request;
            return Task.FromResult(new LlmResponse(200, Encoding.UTF8.GetBytes("{\"text\":\"Synthetic words.\"}")));
        }

        var service = new TranscriptionService("synthetic-key", "https://example.invalid/openai/v1", "whisper-large-v3", "de", 20, Transport);
        var text = await service.TranscribeAsync(new byte[] { 1, 2, 3, 4 }, "recording.wav", CancellationToken.None).ConfigureAwait(false);
        T.Equal(text, "Synthetic words.");
        T.Equal(captured!.Url.AbsoluteUri, "https://example.invalid/openai/v1/audio/transcriptions");
        T.Equal(captured.Headers["Authorization"], "Bearer synthetic-key");
        T.Expect(captured.RawContentType!.StartsWith("multipart/form-data; boundary=", StringComparison.Ordinal), "multipart content type");
        var body = Encoding.UTF8.GetString(captured.RawBody!);
        T.Expect(body.Contains("name=\"model\"", StringComparison.Ordinal) && body.Contains("whisper-large-v3", StringComparison.Ordinal), "model field");
        T.Expect(body.Contains("name=\"language\"", StringComparison.Ordinal), "language field");
        T.Expect(body.Contains("verbose_json", StringComparison.Ordinal), "verbose_json for whisper models");
    }

    public static async Task TestTranscriptionHttpErrorIsFriendly()
    {
        static Task<LlmResponse> Transport(LlmRequest request, CancellationToken ct) =>
            Task.FromResult(new LlmResponse(401, Encoding.UTF8.GetBytes("{\"error\":{\"message\":\"Invalid API Key\"}}")));
        var service = new TranscriptionService("synthetic-key", "https://example.invalid/v1", transport: Transport);
        try
        {
            await service.TranscribeAsync([1, 2], "recording.wav", CancellationToken.None).ConfigureAwait(false);
            T.Expect(false, "expected failure");
        }
        catch (TranscriptionException ex)
        {
            T.Expect(!ex.Message.Contains("synthetic-key", StringComparison.Ordinal), "API key never appears in errors");
        }
    }

    public static async Task TestApiConfigurationValidatesBothEndpoints()
    {
        var calls = new List<(string Key, string Url)>();
        Task<bool> Validator(string key, string url)
        {
            calls.Add((key, url));
            return Task.FromResult(key != "bad-transcription-key");
        }

        var ok = await ApiConfigurationSaveFlow.ValidateAsync(" synthetic-key ", "", "", "", Validator).ConfigureAwait(false);
        T.Equal(ok?.BaseUrl, ProviderUrls.DefaultBaseUrl);
        T.Equal(calls.Count, 1);
        var rejected = await ApiConfigurationSaveFlow.ValidateAsync("synthetic-key", "https://example.invalid/v1", "https://stt.example.invalid/v1", "bad-transcription-key", Validator).ConfigureAwait(false);
        T.Equal(rejected, null);
    }

    public static async Task TestContextInferenceFailureIsNotUsedAsSummary()
    {
        var provider = new FakeProvider(_ => new LlmResponse(500, Encoding.UTF8.GetBytes("{}")));
        var service = new ContextInferenceService("synthetic-key", "https://example.invalid/v1", transport: provider.Send);
        var snapshot = new ForegroundSnapshot("Synthetic Editor", "synthetic.exe", "Synthetic document", null, null, null, "No screenshot");
        var context = await service.InferAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        T.Equal(context.AppName, "Synthetic Editor");
        T.Equal(context.SummaryForPostProcessing, "");
    }

    // ---- Storage ----

    public static void TestSettingsRoundTripAndSecrets()
    {
        var dir = T.TempDirectory();
        try
        {
            var store = new SettingsStore(dir, new PlaintextProtectorForTests());
            var settings = store.LoadSettings();
            T.Equal(settings.HoldShortcut, ShortcutBinding.DefaultHold);
            T.Equal(settings.ToggleShortcut, ShortcutBinding.DefaultToggle);
            settings.CustomVocabulary = "Synthetica";
            settings.CommandModeEnabled = true;
            settings.VoiceMacros.Add(new VoiceMacro { Command = "synthetic", Payload = "payload" });
            store.SaveSettings(settings);
            store.SetSecret(SecretKeys.ApiKey, "synthetic-secret");
            var reloaded = new SettingsStore(dir, new PlaintextProtectorForTests());
            var loaded = reloaded.LoadSettings();
            T.Equal(loaded.CustomVocabulary, "Synthetica");
            T.Equal(loaded.CommandModeEnabled, true);
            T.Equal(loaded.VoiceMacros.Single().Payload, "payload");
            T.Equal(reloaded.GetSecret(SecretKeys.ApiKey), "synthetic-secret");
            T.Expect(!File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("synthetic-secret", StringComparison.Ordinal), "secrets never go to settings.json");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public static void TestCorruptSettingsFallBackToDefaults()
    {
        var dir = T.TempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{ not json");
            var settings = new SettingsStore(dir, new PlaintextProtectorForTests()).LoadSettings();
            T.Equal(settings.HoldShortcut, ShortcutBinding.DefaultHold);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public static void TestSettingsNormalizeClampsValues()
    {
        var settings = new AppSettings { ShortcutStartDelay = double.NaN, SoundVolume = 7, ContextScreenshotMaxDimension = 99999, TranscriptionLanguage = "xx" };
        settings.Normalize();
        T.Equal(settings.ShortcutStartDelay, 0.0);
        T.Equal(settings.SoundVolume, 1.0);
        T.Equal(settings.ContextScreenshotMaxDimension, AppSettings.DefaultContextScreenshotMaxDimension);
        T.Equal(settings.TranscriptionLanguage, "");
        T.Equal(AppSettings.EffectiveTimeout(0), 20.0);
        T.Equal(AppSettings.EffectiveTimeout(10000), 600.0);
    }

    public static void TestHistoryAppendTrimUpdateAndAudio()
    {
        var dir = T.TempDirectory();
        try
        {
            var history = new PipelineHistoryStore(dir, new PlaintextProtectorForTests());
            var audioNames = new List<string>();
            for (var i = 0; i < 4; i++)
            {
                var audio = history.SaveAudio([1, 2, 3, (byte)i]);
                audioNames.Add(audio);
                history.Append(new PipelineHistoryItem { Timestamp = DateTimeOffset.UnixEpoch.AddMinutes(i), RawTranscript = "synthetic " + i, AudioFileName = audio }, 3);
            }

            var items = history.LoadAll();
            T.Equal(items.Count, 3);
            T.Equal(items[0].RawTranscript, "synthetic 3");
            T.Equal(history.LoadAudio(audioNames[0]), null);
            T.SequenceEqual(history.LoadAudio(audioNames[3])!, new byte[] { 1, 2, 3, 3 });
            T.Equal(history.Update(items[1] with { PostProcessingStatus = "updated" }), true);
            T.Equal(history.LoadAll()[1].PostProcessingStatus, "updated");
            history.Delete(items[0].Id);
            T.Equal(history.LoadAll().Count, 2);
            T.Equal(history.LoadAudio("../settings.json"), null);
            history.Clear();
            T.Equal(history.LoadAll().Count, 0);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
