using System.Text;
using System.Text.RegularExpressions;
using FreeFlow.Core.Settings;

namespace FreeFlow.Core.Pipeline;

public sealed record TranscriptCommandParsingResult(string Transcript, bool ShouldPressEnterAfterPaste);

/// <summary>Spoken commands, voice macros and insertion formatting from AppState.swift.</summary>
public static class TranscriptCommands
{
    private static readonly Regex TrailingPressEnter = new(
        @"(?:^|[ \t\r\n,;:\-]+)press[ \t\r\n]+enter[\s\p{P}]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    public static TranscriptCommandParsingResult Parse(string transcript, bool pressEnterCommandEnabled)
    {
        if (!pressEnterCommandEnabled) return new TranscriptCommandParsingResult(transcript.Trim(), false);
        var match = TrailingPressEnter.Match(transcript);
        if (!match.Success) return new TranscriptCommandParsingResult(transcript.Trim(), false);
        var stripped = transcript.Remove(match.Index, match.Length);
        return new TranscriptCommandParsingResult(stripped.Trim(), true);
    }

    /// <summary>Lowercase, strip punctuation, trim. Used to match voice macros.</summary>
    public static string NormalizeForMacro(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
        {
            if (!char.IsPunctuation(c)) builder.Append(c);
        }

        return builder.ToString().Trim();
    }

    public static VoiceMacro? FindMatchingMacro(string transcript, IEnumerable<VoiceMacro> macros)
    {
        var normalized = NormalizeForMacro(transcript);
        if (normalized.Length == 0) return null;
        return macros.FirstOrDefault(m => NormalizeForMacro(m.Command) == normalized);
    }

    /// <summary>Appends a space after sentence-ending punctuation so the next dictation does not jam against it.</summary>
    public static string TextForInsertion(string transcript) =>
        transcript.Length != 0 && ".!?".Contains(transcript[^1], StringComparison.Ordinal) ? transcript + " " : transcript;

    /// <summary>Adds comma/semicolon/newline separated words to the vocabulary, skipping duplicates. Returns what was added.</summary>
    public static (string Vocabulary, string? Added) AddWordsToVocabulary(string currentVocabulary, string pasted)
    {
        if (pasted.Trim().Length == 0) return (currentVocabulary, null);
        static IEnumerable<string> Split(string value) => value.Split(['\n', ',', ';']).Select(w => w.Trim()).Where(w => w.Length != 0);
        var existing = Split(currentVocabulary).Select(w => w.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var newWords = Split(pasted).Where(w => !existing.Contains(w.ToLowerInvariant())).ToList();
        if (newWords.Count == 0) return (currentVocabulary, null);
        var added = string.Join(", ", newWords);
        var vocab = currentVocabulary.Trim();
        if (vocab.Length != 0)
        {
            if (!vocab.EndsWith(',')) vocab += ",";
            vocab += "\n" + added;
        }
        else
        {
            vocab = added;
        }

        return (vocab, added);
    }
}
