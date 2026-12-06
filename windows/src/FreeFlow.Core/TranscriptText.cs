using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FreeFlow.Core;

public sealed class TranscriptionResponseParsingException : Exception
{
    public TranscriptionResponseParsingException() : base("Invalid transcription response") { }
}

/// <summary>Port of TranscriptionResponseParser in Sources/TranscriptTextCore.swift.</summary>
public static class TranscriptionResponseParser
{
    // Whisper can emit these stock phrases for silence or background noise.
    // Only suppress them when segment metadata independently reports a high
    // probability of no speech, which protects genuine short dictations.
    private static readonly HashSet<string> HallucinationPhrases = new(StringComparer.Ordinal)
    {
        "thank you",
        "thank you for watching",
        "thank you very much",
        "thank you so much",
        "thanks for watching",
        "please subscribe",
        "like and subscribe",
        "subtitles by",
        "subtitles by the amara.org community",
        "you",
    };

    private const double HallucinationNoSpeechThreshold = 0.1;

    public static string Parse(byte[] data)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(data);
        }
        catch (JsonException)
        {
            throw new TranscriptionResponseParsingException();
        }

        // Mirror Foundation's JSONSerialization, which rejects top-level fragments.
        if (node is not JsonObject && node is not JsonArray)
        {
            throw new TranscriptionResponseParsingException();
        }

        if (node is JsonObject obj && obj["text"] is JsonValue textValue && textValue.TryGetValue<string>(out var text))
        {
            return IsHallucination(text, obj) ? "" : text;
        }

        var plain = Encoding.UTF8.GetString(data);
        var joined = string.Join(" ", plain.Split(['\r', '\n'])).Trim();
        if (joined.Length == 0)
        {
            throw new TranscriptionResponseParsingException();
        }

        return joined;
    }

    private static bool IsHallucination(string text, JsonObject json)
    {
        var normalized = TrimPunctuationAndWhitespace(text.ToLowerInvariant());
        if (!HallucinationPhrases.Contains(normalized)) return false;
        if (json["segments"] is not JsonArray segments || segments.Count == 0) return false;
        if (segments[0] is not JsonObject first) return false;
        if (first["no_speech_prob"] is not JsonValue probValue) return false;
        if (!probValue.TryGetValue<double>(out var noSpeechProb))
        {
            if (probValue.TryGetValue<int>(out var asInt)) noSpeechProb = asInt;
            else return false;
        }

        return noSpeechProb >= HallucinationNoSpeechThreshold;
    }

    internal static string TrimPunctuationAndWhitespace(string value)
    {
        int start = 0, end = value.Length - 1;
        while (start <= end && (char.IsPunctuation(value[start]) || char.IsWhiteSpace(value[start]))) start++;
        while (end >= start && (char.IsPunctuation(value[end]) || char.IsWhiteSpace(value[end]))) end--;
        return value.Substring(start, end - start + 1);
    }
}

/// <summary>Port of TranscriptOutputSanitizer in Sources/TranscriptTextCore.swift.</summary>
public static class TranscriptOutputSanitizer
{
    private static readonly Regex AssistantPreamble = new(
        @"^\s*(sure|certainly|absolutely|here(?:'s| is)|i(?:'d| would) be happy to|i can)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly HashSet<string> InstructionMarkers = new(StringComparer.Ordinal)
    {
        "ask", "answer", "compose", "create", "draft", "email", "generate", "make",
        "message", "prompt", "reply", "respond", "response", "summarize", "tell",
        "translate", "write", "claude", "chatgpt", "ai", "llm",
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "can", "could",
        "for", "from", "had", "has", "have", "he", "her", "him", "his", "i", "if",
        "in", "into", "is", "it", "its", "just", "me", "my", "of", "on", "or", "our",
        "please", "she", "so", "that", "the", "their", "them", "then", "there", "this",
        "to", "um", "uh", "was", "we", "were", "what", "when", "where", "who", "with",
        "would", "you", "your",
    };

    /// <summary>Verbatim translation deliberately preserves the EMPTY sentinel.</summary>
    public static string VerbatimTranslation(string value) => StripWrappingQuotes(value.Trim());

    public static string PostProcessedTranscript(string value)
    {
        var result = StripWrappingQuotes(value.Trim());
        return result == "EMPTY" ? "" : result;
    }

    public static string CommandModeTranscript(string value) => value.Trim();

    private static string StripWrappingQuotes(string result)
    {
        if (result.Length == 0) return "";
        if (result.Length > 1 && result[0] == '"' && result[^1] == '"')
        {
            result = result[1..^1].Trim();
        }

        return result;
    }

    public static bool AppearsToHaveExecutedInstruction(string rawTranscript, string cleanedTranscript, string outputLanguage)
    {
        if (outputLanguage.Trim().Length != 0) return false;

        var rawTokens = SignificantTokens(rawTranscript);
        var cleanedTokens = SignificantTokens(cleanedTranscript);
        if (rawTokens.Count == 0 || cleanedTokens.Count == 0) return false;

        var rawMarkers = new HashSet<string>(rawTokens.Where(InstructionMarkers.Contains), StringComparer.Ordinal);
        if (rawMarkers.Count == 0) return false;

        var preservedMarkers = rawMarkers.Where(cleanedTokens.Contains).ToList();
        var overlap = rawTokens.Count(cleanedTokens.Contains);
        var overlapRatio = (double)overlap / Math.Max(rawTokens.Count, 1);

        var cleanedHasPreamble = AssistantPreamble.IsMatch(cleanedTranscript);
        var rawHasPreamble = AssistantPreamble.IsMatch(rawTranscript);

        return (cleanedHasPreamble && !rawHasPreamble) || (preservedMarkers.Count == 0 && overlapRatio < 0.35);
    }

    internal static HashSet<string> SignificantTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var current = new StringBuilder();

        void Flush()
        {
            if (current.Length == 0) return;
            var token = current.ToString();
            current.Clear();
            if (new StringInfo(token).LengthInTextElements > 1 && !StopWords.Contains(token)) tokens.Add(token);
        }

        foreach (var rune in text.ToLowerInvariant().EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune)) current.Append(rune.ToString());
            else Flush();
        }

        Flush();
        return tokens;
    }
}
