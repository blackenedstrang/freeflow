using System.Text;
using System.Text.Json.Nodes;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;

namespace FreeFlow.Core.Tests;

/// <summary>Backup-provider failover with fake transports (no network, synthetic data).</summary>
internal static class FailoverTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static LlmResponse Json(int status, string body, Dictionary<string, string>? headers = null) =>
        new(status, Encoding.UTF8.GetBytes(body), headers);

    private static LlmResponse RateLimited(double retryAfter = 30) =>
        Json(429, "{\"error\":{\"message\":\"rate limited\"}}", new Dictionary<string, string> { ["retry-after"] = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture) });

    private static LlmResponse Transcript(string text) => Json(200, new JsonObject { ["text"] = text }.ToJsonString());

    private static LlmResponse Chat(string content) =>
        Json(200, new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["message"] = new JsonObject { ["content"] = content } }) }.ToJsonString());

    /// <summary>A transport that answers per host and counts calls per host.</summary>
    private sealed class Hosts
    {
        private readonly Dictionary<string, Func<LlmResponse>> _answers = new(StringComparer.Ordinal);

        public Dictionary<string, int> Calls { get; } = new(StringComparer.Ordinal);

        public Hosts On(string host, Func<LlmResponse> answer)
        {
            _answers[host] = answer;
            return this;
        }

        public Task<LlmResponse> Send(LlmRequest request, CancellationToken ct)
        {
            var host = request.Url.Host;
            Calls[host] = Calls.GetValueOrDefault(host) + 1;
            return Task.FromResult(_answers[host]());
        }
    }

    private static TranscriptionProvider Provider(string label, string host, Hosts hosts, bool isBackup) =>
        new(label, ProviderRoster.CooldownKey("transcription", $"https://{host}/v1", "model"),
            new TranscriptionService("synthetic-key", $"https://{host}/v1", "model", null, 20, hosts.Send), isBackup);

    public static async Task TestTranscriptionFailsOverOnRateLimitAndReturnsAfterCooldown()
    {
        var now = Start;
        var cooldowns = new LlmCooldownManager(new InMemoryKeyValueStore(), () => now);
        var primaryLimited = true;
        var hosts = new Hosts()
            .On("main.example.invalid", () => primaryLimited ? RateLimited(30) : Transcript("from main"))
            .On("backup-a.example.invalid", () => RateLimited(30))
            .On("backup-b.example.invalid", () => Transcript("from backup b"));
        var transcriber = new FailoverTranscriber(
            [Provider("main provider", "main.example.invalid", hosts, false), Provider("A", "backup-a.example.invalid", hosts, true), Provider("B", "backup-b.example.invalid", hosts, true)],
            cooldowns);

        var (text, provider) = await transcriber.TranscribeAsync([1, 2], "recording.wav", CancellationToken.None).ConfigureAwait(false);
        T.Equal(text, "from backup b");
        T.Equal(provider.Label, "B");
        T.Equal(provider.IsBackup, true);

        // Main and A are cooling down: only B is asked.
        var (again, _) = await transcriber.TranscribeAsync([1, 2], "recording.wav", CancellationToken.None).ConfigureAwait(false);
        T.Equal(again, "from backup b");
        T.Equal(hosts.Calls["main.example.invalid"], 1);
        T.Equal(hosts.Calls["backup-a.example.invalid"], 1);

        // After the cooldown the main provider is used again.
        now = now.AddSeconds(31);
        primaryLimited = false;
        var (back, mainProvider) = await transcriber.TranscribeAsync([1, 2], "recording.wav", CancellationToken.None).ConfigureAwait(false);
        T.Equal(back, "from main");
        T.Equal(mainProvider.IsBackup, false);
    }

    public static async Task TestTranscriptionDoesNotFailOverOnOtherErrors()
    {
        var hosts = new Hosts()
            .On("main.example.invalid", () => Json(401, "{}"))
            .On("backup.example.invalid", () => Transcript("should not be used"));
        var transcriber = new FailoverTranscriber(
            [Provider("main provider", "main.example.invalid", hosts, false), Provider("Backup", "backup.example.invalid", hosts, true)],
            new LlmCooldownManager(new InMemoryKeyValueStore()));
        try
        {
            await transcriber.TranscribeAsync([1], "recording.wav", CancellationToken.None).ConfigureAwait(false);
            T.Expect(false, "expected the 401 to surface");
        }
        catch (TranscriptionException ex)
        {
            T.Expect(!ex.IsRateLimited, "401 is not a rate limit");
        }

        T.Expect(!hosts.Calls.ContainsKey("backup.example.invalid"), "a non-429 error must not send audio to a backup");
    }

    public static async Task TestTranscriptionAllLimitedSurfacesRateLimit()
    {
        var hosts = new Hosts().On("main.example.invalid", () => RateLimited()).On("backup.example.invalid", () => RateLimited());
        var transcriber = new FailoverTranscriber(
            [Provider("main provider", "main.example.invalid", hosts, false), Provider("Backup", "backup.example.invalid", hosts, true)],
            new LlmCooldownManager(new InMemoryKeyValueStore()));
        try
        {
            await transcriber.TranscribeAsync([1], "recording.wav", CancellationToken.None).ConfigureAwait(false);
            T.Expect(false, "expected a rate-limit error");
        }
        catch (TranscriptionException ex)
        {
            T.Expect(ex.IsRateLimited, "the final error is the rate limit");
        }
    }

    private static PostProcessingService Chatter(string host, Hosts hosts, LlmCooldownManager cooldowns, string model, string scope = "") =>
        new("synthetic-key", $"https://{host}/v1", cooldowns, model, model, true, 20, hosts.Send, scope);

    public static async Task TestCleanupFailsOverAndReportsBackup()
    {
        var cooldowns = new LlmCooldownManager(new InMemoryKeyValueStore());
        var hosts = new Hosts()
            .On("main.example.invalid", () => RateLimited())
            .On("backup.example.invalid", () => Chat("Synthetic cleaned text."));
        var processor = new FailoverPostProcessor(
        [
            ("main provider", Chatter("main.example.invalid", hosts, cooldowns, "shared-model")),
            ("Backup", Chatter("backup.example.invalid", hosts, cooldowns, "shared-model", ProviderRoster.ChatCooldownScope("https://backup.example.invalid/v1"))),
        ]);
        var result = await processor.PostProcessAsync("synthetic words", "", "").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic cleaned text.");
        T.Equal(processor.LastBackupLabel, "Backup");

        // Same model name at both providers: the main provider's cooldown must not block the backup.
        var second = await processor.PostProcessAsync("synthetic words", "", "").ConfigureAwait(false);
        T.Equal(second.Transcript, "Synthetic cleaned text.");
        T.Equal(processor.LastBackupLabel, "Backup");
        T.Equal(hosts.Calls["main.example.invalid"], 1); // skipped while cooling down (circuit breaker)
    }

    public static async Task TestCleanupDoesNotFailOverOnServerError()
    {
        var cooldowns = new LlmCooldownManager(new InMemoryKeyValueStore());
        var hosts = new Hosts()
            .On("main.example.invalid", () => Json(500, "{}"))
            .On("backup.example.invalid", () => Chat("should not be used"));
        var processor = new FailoverPostProcessor(
        [
            ("main provider", Chatter("main.example.invalid", hosts, cooldowns, "model")),
            ("Backup", Chatter("backup.example.invalid", hosts, cooldowns, "model", "provider:chat:backup.example.invalid/")),
        ]);
        T.Throws<PostProcessingException>(() => processor.PostProcessAsync("synthetic words", "", "").GetAwaiter().GetResult());
        T.Expect(!hosts.Calls.ContainsKey("backup.example.invalid"), "a 500 must not fail over");
        T.Equal(processor.LastBackupLabel, null);
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public static async Task TestContextFailsOverOn429()
    {
        var hosts = new Hosts()
            .On("main.example.invalid", () => RateLimited())
            .On("backup.example.invalid", () => Chat("The user is editing a synthetic note. They are dictating."));
        var snapshot = new ForegroundSnapshot("Synthetic Editor", "synthetic.exe", "Synthetic note", null, null, null, "No screenshot");
        var (context, label) = await ContextFailover.InferAsync(
        [
            ("main provider", new ContextInferenceService("synthetic-key", "https://main.example.invalid/v1", "", "model", 20, hosts.Send)),
            ("Backup", new ContextInferenceService("synthetic-key", "https://backup.example.invalid/v1", "", "model", 20, hosts.Send)),
        ], snapshot, CancellationToken.None).ConfigureAwait(false);
        T.Equal(label, "Backup");
        T.Expect(context.SummaryForPostProcessing.Contains("synthetic note", StringComparison.Ordinal), "backup summary is used");
    }

    public static async Task TestTranscriptionSkipsBrokenBackupAfterRateLimit()
    {
        var hosts = new Hosts()
            .On("main.example.invalid", () => RateLimited())
            .On("broken.example.invalid", () => Json(401, "{}"))
            .On("good.example.invalid", () => Transcript("from good backup"));
        var transcriber = new FailoverTranscriber(
            [Provider("main provider", "main.example.invalid", hosts, false), Provider("Broken", "broken.example.invalid", hosts, true), Provider("Good", "good.example.invalid", hosts, true)],
            new LlmCooldownManager(new InMemoryKeyValueStore()));
        var (text, provider) = await transcriber.TranscribeAsync([1], "recording.wav", CancellationToken.None).ConfigureAwait(false);
        T.Equal(text, "from good backup");
        T.Equal(provider.Label, "Good");
    }

    public static async Task TestTranscriptionCooldownIsCappedAndNotPersisted()
    {
        var now = Start;
        var store = new InMemoryKeyValueStore();
        var cooldowns = new LlmCooldownManager(store, () => now);
        var mainLimited = true;
        var hosts = new Hosts()
            .On("main.example.invalid", () => mainLimited ? RateLimited(20 * 3600) : Transcript("from main"))
            .On("backup.example.invalid", () => Transcript("from backup"));
        var transcriber = new FailoverTranscriber(
            [Provider("main provider", "main.example.invalid", hosts, false), Provider("Backup", "backup.example.invalid", hosts, true)],
            cooldowns);
        await transcriber.TranscribeAsync([1], "recording.wav", CancellationToken.None).ConfigureAwait(false);
        var key = ProviderRoster.CooldownKey("transcription", "https://main.example.invalid/v1", "model");
        T.Equal(store.GetString(LlmCooldownManager.StoreKey(key)), null);
        T.Equal(new LlmCooldownManager(store, () => now).IsInCooldown(key), false); // nothing survives a restart
        now = now.AddSeconds(FailoverTranscriber.MaxCooldownSeconds + 1);
        mainLimited = false;
        var (text, _) = await transcriber.TranscribeAsync([1], "recording.wav", CancellationToken.None).ConfigureAwait(false);
        T.Equal(text, "from main");
    }

    public static async Task TestCleanupSkipsBrokenBackupAfterRateLimit()
    {
        var cooldowns = new LlmCooldownManager(new InMemoryKeyValueStore());
        var hosts = new Hosts()
            .On("main.example.invalid", () => RateLimited())
            .On("broken.example.invalid", () => Json(500, "{}"))
            .On("good.example.invalid", () => Chat("Synthetic cleaned text."));
        var processor = new FailoverPostProcessor(
        [
            ("main provider", Chatter("main.example.invalid", hosts, cooldowns, "model")),
            ("Broken", Chatter("broken.example.invalid", hosts, cooldowns, "model", "provider:chat:broken.example.invalid/")),
            ("Good", Chatter("good.example.invalid", hosts, cooldowns, "model", "provider:chat:good.example.invalid/")),
        ]);
        var result = await processor.PostProcessAsync("synthetic words", "", "").ConfigureAwait(false);
        T.Equal(result.Transcript, "Synthetic cleaned text.");
        T.Equal(processor.LastBackupLabel, "Good");
    }

    public static async Task TestContextSkipsBrokenBackupAfterRateLimit()
    {
        var hosts = new Hosts()
            .On("main.example.invalid", () => RateLimited())
            .On("broken.example.invalid", () => Json(401, "{}"))
            .On("good.example.invalid", () => Chat("The user is editing a synthetic note. They are dictating."));
        var snapshot = new ForegroundSnapshot("Synthetic Editor", "synthetic.exe", "Synthetic note", null, null, null, "No screenshot");
        var (context, label) = await ContextFailover.InferAsync(
        [
            ("main provider", new ContextInferenceService("synthetic-key", "https://main.example.invalid/v1", "", "model", 20, hosts.Send)),
            ("Broken", new ContextInferenceService("synthetic-key", "https://broken.example.invalid/v1", "", "model", 20, hosts.Send)),
            ("Good", new ContextInferenceService("synthetic-key", "https://good.example.invalid/v1", "", "model", 20, hosts.Send)),
        ], snapshot, CancellationToken.None).ConfigureAwait(false);
        T.Equal(label, "Good");
        T.Expect(context.SummaryForPostProcessing.Contains("synthetic note", StringComparison.Ordinal), "good backup's summary is used");
    }

    public static void TestUsableBackupsEnforceDifferentServicesAtRunTime()
    {
        var settings = WithBackups(
            Backup("Same as main", "https://api.groq.com/openai/v1"),
            Backup("Mistral", "https://api.mistral.ai/v1"),
            Backup("Mistral again", chatUrl: "https://api.mistral.ai/v1"),
            Backup("Off", "https://api.openai.com/v1"),
            Backup("Local", "http://localhost:8000/v1"));
        settings.BackupProviders[3].Enabled = false;
        T.SequenceEqual(ProviderRoster.UsableBackups(settings).Select(b => b.Backup.Name), ["Mistral", "Local"]);
        T.SequenceEqual(ProviderRoster.UsableBackups(settings).Select(b => b.Index), [1, 4]);
    }

    public static void TestLocalOnlyDetection()
    {
        T.Equal(ProviderRoster.IsLocalOnly(Backup("Local", "http://localhost:8000/v1")), true);
        T.Equal(ProviderRoster.IsLocalOnly(Backup("Loopback", "http://127.0.0.1:9000/v1", "http://localhost:1234/v1")), true);
        T.Equal(ProviderRoster.IsLocalOnly(Backup("Mixed", "http://localhost:8000/v1", "https://api.mistral.ai/v1")), false);
        T.Equal(ProviderRoster.IsLocalOnly(Backup("Look-alike", "https://localhost.example.invalid/v1")), false);
        T.Equal(ProviderRoster.IsLocalOnly(Backup("Empty")), false);
    }

    // ---- Validation ----

    private static AppSettings WithBackups(params BackupProvider[] backups) => new()
    {
        ApiBaseUrl = "https://api.groq.com/openai/v1",
        BackupProviders = backups.ToList(),
    };

    private static BackupProvider Backup(string name, string transcriptionUrl = "", string chatUrl = "") => new()
    {
        Name = name,
        TranscriptionBaseUrl = transcriptionUrl,
        TranscriptionModel = transcriptionUrl.Length == 0 ? "" : "synthetic-stt",
        ChatBaseUrl = chatUrl,
        ChatModel = chatUrl.Length == 0 ? "" : "synthetic-chat",
    };

    public static void TestValidationAcceptsDistinctProviders()
    {
        T.Equal(ProviderRoster.Validate(WithBackups(
            Backup("Mistral", "https://api.mistral.ai/v1", "https://api.mistral.ai/v1"),
            Backup("Local", "http://localhost:8000/v1"),
            Backup("Fireworks", "https://audio.example.invalid/v1", "https://api.example.invalid/inference/v1"))), null);
    }

    public static void TestValidationRejectsSameServiceAsMainProvider()
    {
        var error = ProviderRoster.Validate(WithBackups(Backup("Second Groq", "https://api.groq.com/openai/v1")));
        T.Expect(error is not null && error.Contains("same service as your main provider", StringComparison.Ordinal) && error.Contains("Groq", StringComparison.Ordinal),
            $"second Groq key must be refused with the terms explanation, got: {error}");
        var viaTranscriptionUrl = new AppSettings
        {
            ApiBaseUrl = "https://api.groq.com/openai/v1",
            TranscriptionApiUrl = "https://stt.example.invalid/v1",
            BackupProviders = [Backup("Dup", "https://STT.example.invalid/v1/")],
        };
        T.Expect(ProviderRoster.Validate(viaTranscriptionUrl) is not null, "main transcription host counts as the main provider too (case-insensitive)");
    }

    public static void TestValidationRejectsDuplicateBackups()
    {
        var error = ProviderRoster.Validate(WithBackups(
            Backup("OpenAI 1", chatUrl: "https://api.openai.com/v1"),
            Backup("OpenAI 2", "https://api.openai.com/v1")));
        T.Expect(error is not null && error.Contains("same service", StringComparison.Ordinal), $"two entries for one provider must be refused, got: {error}");
        T.Equal(ProviderRoster.Validate(WithBackups(Backup("Local A", "http://localhost:8000/v1"), Backup("Local B", "http://localhost:9000/v1"))), null);
    }

    public static void TestValidationRequiresNameUrlAndModel()
    {
        T.Equal(ProviderRoster.Validate(WithBackups(Backup("", "https://api.mistral.ai/v1"))), "Give backup provider 1 a name.");
        T.Expect(ProviderRoster.Validate(WithBackups(Backup("Empty"))) is not null, "needs at least one URL");
        T.Expect(ProviderRoster.Validate(WithBackups(Backup("Bad", "ftp://example.invalid"))) is not null, "needs http(s)");
        var noModel = Backup("No model", "https://api.mistral.ai/v1");
        noModel.TranscriptionModel = "";
        T.Expect(ProviderRoster.Validate(WithBackups(noModel)) is not null, "needs a model");
    }

    public static void TestBackupProvidersRoundTripWithoutKeysInSettings()
    {
        var dir = T.TempDirectory();
        try
        {
            var store = new SettingsStore(dir, new PlaintextProtectorForTests());
            var settings = store.LoadSettings();
            var backup = Backup("Mistral", "https://api.mistral.ai/v1");
            settings.BackupProviders.Add(backup);
            store.SaveSettings(settings);
            store.SetSecret(SecretKeys.BackupProviderKey(backup.Id), "synthetic-backup-key");
            var reloaded = new SettingsStore(dir, new PlaintextProtectorForTests());
            var loaded = reloaded.LoadSettings();
            T.Equal(loaded.BackupProviders.Single().TranscriptionBaseUrl, "https://api.mistral.ai/v1");
            T.Equal(reloaded.GetSecret(SecretKeys.BackupProviderKey(backup.Id)), "synthetic-backup-key");
            T.Expect(!File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("synthetic-backup-key", StringComparison.Ordinal), "backup keys never go to settings.json");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
