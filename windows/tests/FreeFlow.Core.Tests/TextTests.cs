using System.Text;
using System.Text.Json.Nodes;
using FreeFlow.Core.Audio;
using FreeFlow.Core.Pipeline;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;

namespace FreeFlow.Core.Tests;

internal static class TextTests
{
    private static byte[] Json(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    public static void TestJsonTranscriptParsing()
    {
        T.Equal(TranscriptionResponseParser.Parse(Json(new JsonObject { ["text"] = "Synthetic transcript." })), "Synthetic transcript.");
        T.Equal(TranscriptionResponseParser.Parse(Json(new JsonObject { ["text"] = "" })), "");
    }

    public static void TestNonTranscriptJsonFallsBackToUtf8() =>
        T.Equal(TranscriptionResponseParser.Parse(Encoding.UTF8.GetBytes("{\n  \"synthetic\": \"fallback\"\n}")), "{   \"synthetic\": \"fallback\" }");

    public static void TestInvalidTranscriptResponses()
    {
        foreach (var data in new[] { Array.Empty<byte>(), Encoding.UTF8.GetBytes(" \n\t "), Encoding.UTF8.GetBytes("{malformed synthetic JSON"), new byte[] { 0xFF, 0xFE } })
        {
            T.Throws<TranscriptionResponseParsingException>(() => TranscriptionResponseParser.Parse(data));
        }
    }

    public static void TestHallucinationFilter()
    {
        static JsonObject Response(string text, double? noSpeech) => new()
        {
            ["text"] = text,
            ["segments"] = new JsonArray(noSpeech is { } p ? new JsonObject { ["no_speech_prob"] = p } : new JsonObject { ["synthetic"] = true }),
        };
        T.Equal(TranscriptionResponseParser.Parse(Json(Response("Thank you.", 0.1))), "");
        T.Equal(TranscriptionResponseParser.Parse(Json(Response("  THANK YOU FOR WATCHING!!!  ", 0.9))), "");
        T.Equal(TranscriptionResponseParser.Parse(Json(Response("Thank you.", 0.099))), "Thank you.");
        T.Equal(TranscriptionResponseParser.Parse(Json(Response("Thank you.", null))), "Thank you.");
        T.Equal(TranscriptionResponseParser.Parse(Json(Response("Synthetic project update.", 0.95))), "Synthetic project update.");
    }

    public static void TestSanitizers()
    {
        T.Equal(TranscriptOutputSanitizer.PostProcessedTranscript("  \"Synthetic output.\" \n"), "Synthetic output.");
        T.Equal(TranscriptOutputSanitizer.PostProcessedTranscript("EMPTY"), "");
        T.Equal(TranscriptOutputSanitizer.PostProcessedTranscript("\"EMPTY\""), "");
        T.Equal(TranscriptOutputSanitizer.PostProcessedTranscript("empty"), "empty");
        T.Equal(TranscriptOutputSanitizer.VerbatimTranslation("  \"EMPTY\"  "), "EMPTY");
        T.Equal(TranscriptOutputSanitizer.CommandModeTranscript("  \"Keep command quotes\" \n"), "\"Keep command quotes\"");
    }

    public static void TestInstructionExecutionGuard()
    {
        T.Expect(TranscriptOutputSanitizer.AppearsToHaveExecutedInstruction("Write an email asking Alex for the synthetic report.", "Sure, here's a draft: Hello Alex, please send the report.", ""), "assistant-style output");
        T.Expect(TranscriptOutputSanitizer.AppearsToHaveExecutedInstruction("Write a haiku about synthetic rain.", "Soft drizzle taps windows.", ""), "low overlap");
        T.Expect(!TranscriptOutputSanitizer.AppearsToHaveExecutedInstruction("Write an email asking Alex for the synthetic report.", "Write an email asking Alex for the synthetic report.", ""), "faithful");
        T.Expect(!TranscriptOutputSanitizer.AppearsToHaveExecutedInstruction("The synthetic launch is Friday.", "Sure, the synthetic launch is Friday.", ""), "no instruction marker");
        T.Expect(!TranscriptOutputSanitizer.AppearsToHaveExecutedInstruction("Translate the synthetic update.", "Aggiornamento sintetico.", "Italian"), "translation bypass");
    }

    public static void TestPressEnterCommand()
    {
        T.Equal(TranscriptCommands.Parse("Send the synthetic note, press enter.", true), new TranscriptCommandParsingResult("Send the synthetic note", true));
        T.Equal(TranscriptCommands.Parse("press enter", true), new TranscriptCommandParsingResult("", true));
        T.Equal(TranscriptCommands.Parse("Send it, press enter.", false), new TranscriptCommandParsingResult("Send it, press enter.", false));
        T.Equal(TranscriptCommands.Parse("Do not press enter here", true).ShouldPressEnterAfterPaste, false);
    }

    public static void TestVoiceMacrosAndInsertionText()
    {
        var macros = new List<VoiceMacro> { new() { Command = "Synthetic Signature", Payload = "— Sent by a test" } };
        T.Equal(TranscriptCommands.FindMatchingMacro("synthetic signature!", macros)?.Payload, "— Sent by a test");
        T.Equal(TranscriptCommands.FindMatchingMacro("synthetic signature please", macros), null);
        T.Equal(TranscriptCommands.TextForInsertion("Done."), "Done. ");
        T.Equal(TranscriptCommands.TextForInsertion("Done"), "Done");
    }

    public static void TestAddWordsToVocabulary()
    {
        T.Equal(TranscriptCommands.AddWordsToVocabulary("", "Synthetica"), ("Synthetica", "Synthetica"));
        T.Equal(TranscriptCommands.AddWordsToVocabulary("Synthetica", "synthetica"), ("Synthetica", (string?)null));
        T.Equal(TranscriptCommands.AddWordsToVocabulary("Synthetica", "Fooble, Barnacle"), ("Synthetica,\nFooble, Barnacle", "Fooble, Barnacle"));
    }

    public static void TestCooldownHeaders()
    {
        static (double, bool) Cooldown(Dictionary<string, string> headers) =>
            LlmCooldownManager.RateLimitCooldown(name => headers.TryGetValue(name, out var v) ? v : null);
        var daily = Cooldown(new() { ["x-ratelimit-remaining-requests"] = "0", ["x-ratelimit-reset-requests"] = "2m59.56s", ["retry-after"] = "2" });
        T.Approximately(daily.Item1, 179.56);
        T.Equal(daily.Item2, true);
        var notExhausted = Cooldown(new() { ["x-ratelimit-remaining-requests"] = "1", ["x-ratelimit-reset-requests"] = "1h", ["retry-after"] = "7.66" });
        T.Approximately(notExhausted.Item1, 7.66);
        T.Equal(notExhausted.Item2, false);
        T.Approximately(Cooldown(new() { ["retry-after"] = "120ms" }).Item1, 0.12);
        T.Approximately(Cooldown(new() { ["retry-after"] = "1h2m3.5s" }).Item1, 3723.5);
        T.Approximately(Cooldown(new() { ["x-ratelimit-reset-tokens"] = "8.25s" }).Item1, 8.25);
        foreach (var invalid in new[] { "-3", "nan", "inf", "1d", "1h30", "" })
        {
            var r = Cooldown(new() { ["retry-after"] = invalid });
            T.Approximately(r.Item1, 60);
            T.Equal(r.Item2, false);
        }

        T.Equal(LlmCooldownManager.StoreKey("openai/gpt-oss-20b"), "llm_cooldown_expiry_openai/gpt-oss-20b");
    }

    public static void TestCooldownSelectsFallback()
    {
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var store = new InMemoryKeyValueStore();
        var manager = new LlmCooldownManager(store, () => now);
        T.Equal(manager.EffectivePrimary("primary", "fallback"), "primary");
        manager.SetCooldown("primary", 30);
        T.Equal(manager.IsInCooldown("primary"), true);
        T.Equal(manager.EffectivePrimary("primary", "fallback"), "fallback");
        now = now.AddSeconds(31);
        T.Equal(manager.IsInCooldown("primary"), false);
    }

    public static void TestRealtimeUrlDerivation()
    {
        T.Equal(RealtimeTranscriptionService.DeriveWebSocketUrl("https://api.example.invalid/v1")?.AbsoluteUri, "wss://api.example.invalid/v1/realtime?intent=transcription");
        T.Equal(RealtimeTranscriptionService.DeriveWebSocketUrl("http://localhost:8080/")?.AbsoluteUri, "ws://localhost:8080/v1/realtime?intent=transcription");
        T.Equal(RealtimeTranscriptionService.DeriveWebSocketUrl("https://api.example.invalid/v1?intent=custom")?.AbsoluteUri, "wss://api.example.invalid/v1/realtime?intent=custom");
        T.Equal(RealtimeTranscriptionService.DeriveWebSocketUrl("ftp://example.invalid"), null);
        T.Equal(RealtimeTranscriptionService.DeriveWebSocketUrl("not a url"), null);
    }

    public static void TestErrorPresentation()
    {
        T.Equal(TranscriptionErrorPresentation.Message(new ProviderTimeoutException(TimeSpan.FromSeconds(20)), true), "Request timed out — try again");
        T.Equal(TranscriptionErrorPresentation.Message(new ProviderTimeoutException(TimeSpan.FromSeconds(20)), false), "No internet — check connection");
        T.Equal(TranscriptionErrorPresentation.Message(new ProviderNetworkException("Could not reach the provider.", new HttpRequestException("synthetic")), true), "No internet — check connection");
        T.Equal(TranscriptionErrorPresentation.Message(new InvalidOperationException("Synthetic failure"), true), "Synthetic failure");
    }

    public static void TestWavEncodingAndResampling()
    {
        var pcm = new byte[3200]; // 0.1 s of 16 kHz mono silence
        var wav = WavEncoder.Encode(pcm, 16000);
        T.Equal(wav.Length, 44 + pcm.Length);
        T.Equal(Encoding.ASCII.GetString(wav, 0, 4), "RIFF");
        T.Equal(Encoding.ASCII.GetString(wav, 8, 4), "WAVE");
        T.Equal(BitConverter.ToInt32(wav, 24), 16000);
        T.Equal(WavEncoder.Rms(pcm), 0f);
        var resampled = new Pcm16Resampler(16000, 24000).Process(pcm);
        T.Expect(Math.Abs(resampled.Length - 4800) <= 4, $"16k→24k should produce ~4800 bytes, got {resampled.Length}");
    }

    public static void TestDuplicateMicrophoneNamesGetDistinctIds()
    {
        string[] names = ["Microphone (USB Audio Device)", "Line In", "Microphone (USB Audio Device)"];
        var ids = AudioDeviceIds.Assign(names);
        T.SequenceEqual(ids.Select(i => i.Id), ["Microphone (USB Audio Device)", "Line In", "Microphone (USB Audio Device)#2"]);
        T.Equal(ids[2].DisplayName, "Microphone (USB Audio Device) (2)");
        T.Equal(AudioDeviceIds.IndexOf(names, "Microphone (USB Audio Device)#2"), 2);
        T.Equal(AudioDeviceIds.IndexOf(names, "Microphone (USB Audio Device)"), 0);
        T.Equal(AudioDeviceIds.IndexOf(names, "Unplugged mic"), -1);
    }

    public static void TestWavDecoderRoundTripsAndRejectsOtherFormats()
    {
        var pcm = new byte[] { 1, 0, 2, 0, 0xFF, 0x7F };
        T.SequenceEqual(WavDecoder.ReadPcm16Mono(WavEncoder.Encode(pcm, 16000), 16000)!, pcm);
        T.Equal(WavDecoder.ReadPcm16Mono(WavEncoder.Encode(pcm, 24000), 16000), null);
        T.Equal(WavDecoder.ReadPcm16Mono(WavEncoder.Encode(pcm, 16000, channels: 2), 16000), null);
        T.Equal(WavDecoder.ReadPcm16Mono(Encoding.ASCII.GetBytes("not a wav file at all"), 16000), null);
    }

    public static void TestModelConfiguration()
    {
        T.Equal(ModelConfiguration.StripThinkTags("<think>synthetic reasoning</think>Answer."), "Answer.");
        T.Expect(ModelConfiguration.TranscriptionModels.Contains("whisper-large-v3"), "default transcription model is listed");
    }

    public static void TestCleanupPromptLanguageDirectives()
    {
        foreach (var language in new[] { "", "  ", "English" })
        {
            T.Equal(PostProcessingService.CleanupSystemPrompt("", "", language), Prompts.DefaultSystemPrompt);
        }

        var russian = PostProcessingService.CleanupSystemPrompt("", "", "Russian");
        T.Expect(russian.StartsWith(Prompts.DefaultSystemPrompt, StringComparison.Ordinal), "directive only appends");
        T.Expect(russian.Contains("The dictation is primarily in Russian", StringComparison.Ordinal), "language named");
        T.Equal(PostProcessingService.CleanupSystemPrompt("", "German", "Russian"), PostProcessingService.ApplyOutputLanguage(Prompts.DefaultSystemPrompt, "German"));
        var custom = PostProcessingService.CleanupSystemPrompt("Synthetic custom prompt.", "", "Russian");
        T.Expect(custom.StartsWith("Synthetic custom prompt.", StringComparison.Ordinal) && !custom.Contains(Prompts.DefaultSystemPrompt, StringComparison.Ordinal), "custom replaces default");
    }
}
