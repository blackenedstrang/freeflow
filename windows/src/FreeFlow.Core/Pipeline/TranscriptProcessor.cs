using FreeFlow.Core.History;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;

namespace FreeFlow.Core.Pipeline;

public enum CommandInvocation
{
    Automatic,
    Manual,
}

/// <summary>Dictation, or an Edit Mode transform of selected text.</summary>
public sealed record SessionIntent(CommandInvocation? Invocation, string? SelectedText)
{
    public static readonly SessionIntent Dictation = new(null, null);

    public static SessionIntent Command(CommandInvocation invocation, string selectedText) => new(invocation, selectedText);

    public bool IsCommandMode => Invocation is not null;

    public PipelineHistoryItemIntent PersistedIntent => Invocation switch
    {
        CommandInvocation.Automatic => PipelineHistoryItemIntent.CommandAutomatic,
        CommandInvocation.Manual => PipelineHistoryItemIntent.CommandManual,
        _ => PipelineHistoryItemIntent.Dictation,
    };

    public static SessionIntent FromPersisted(PipelineHistoryItemIntent intent, string? selectedText) => intent switch
    {
        PipelineHistoryItemIntent.CommandAutomatic when selectedText is not null => Command(CommandInvocation.Automatic, selectedText),
        PipelineHistoryItemIntent.CommandManual when selectedText is not null => Command(CommandInvocation.Manual, selectedText),
        _ => Dictation,
    };
}

public enum TranscriptProcessingOutcomeKind
{
    SkippedEmptyRawTranscript,
    VoiceMacro,
    PostProcessingSucceeded,
    PostProcessingFailedFallback,
    PreservedExactWording,
    PreservedExactWordingTranslated,
    PreservedExactWordingTranslationFailedFallback,
    CommandModeSucceeded,
    CommandModeFailedFallback,
}

public sealed record TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind Kind, string? MacroCommand = null, CommandInvocation? Invocation = null)
{
    public bool IsRawFallback => Kind is TranscriptProcessingOutcomeKind.PostProcessingFailedFallback
        or TranscriptProcessingOutcomeKind.PreservedExactWordingTranslationFailedFallback;

    public string StatusMessage(bool isRetry = false)
    {
        var invocation = Invocation == CommandInvocation.Manual ? "manual" : "automatic";
        return Kind switch
        {
            TranscriptProcessingOutcomeKind.SkippedEmptyRawTranscript => "Skipped macros and post-processing for empty raw transcript",
            TranscriptProcessingOutcomeKind.VoiceMacro => $"Voice macro used: {MacroCommand}",
            TranscriptProcessingOutcomeKind.PostProcessingSucceeded => isRetry ? "Post-processing succeeded (retried)" : "Post-processing succeeded",
            TranscriptProcessingOutcomeKind.PostProcessingFailedFallback => isRetry
                ? "Post-processing failed on retry, using raw transcript"
                : "Post-processing failed, using raw transcript",
            TranscriptProcessingOutcomeKind.PreservedExactWording => "Preserved exact wording, skipped post-processing",
            TranscriptProcessingOutcomeKind.PreservedExactWordingTranslated => "Preserved exact wording, translated to output language",
            TranscriptProcessingOutcomeKind.PreservedExactWordingTranslationFailedFallback => "Verbatim translation failed, using untranslated raw transcript",
            TranscriptProcessingOutcomeKind.CommandModeSucceeded => $"Edit mode succeeded ({invocation})",
            TranscriptProcessingOutcomeKind.CommandModeFailedFallback => $"Edit mode failed, using selected text ({invocation})",
            _ => "",
        };
    }

    public static string StatusMessage(TranscriptProcessingOutcome outcome, TranscriptCommandParsingResult parsed, bool isRetry = false)
    {
        var status = outcome.StatusMessage(isRetry);
        return parsed.ShouldPressEnterAfterPaste ? status + "; detected press enter command" : status;
    }
}

public sealed record TranscriptProcessingResult(string FinalTranscript, TranscriptProcessingOutcome Outcome, string Prompt);

/// <summary>Decides between Edit Mode, voice macros, verbatim output and cleanup. Port of AppState.processTranscript.</summary>
public static class TranscriptProcessor
{
    public static async Task<TranscriptProcessingResult> ProcessAsync(
        string rawTranscript,
        SessionIntent intent,
        DictationContext context,
        PostProcessingService postProcessing,
        IReadOnlyList<VoiceMacro> macros,
        string customVocabulary,
        string customSystemPrompt,
        string outputLanguage,
        string dictationLanguage,
        bool preserveExactWording,
        Func<string>? contextSummaryProvider,
        CancellationToken cancellationToken)
    {
        var trimmed = rawTranscript.Trim();
        if (trimmed.Length == 0) return new TranscriptProcessingResult("", new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.SkippedEmptyRawTranscript), "");

        if (intent.Invocation is { } invocation && intent.SelectedText is { } selectedText)
        {
            try
            {
                var result = await postProcessing.CommandTransformAsync(
                    selectedText, rawTranscript, context.SummaryForPostProcessing, customVocabulary, outputLanguage, contextSummaryProvider, cancellationToken).ConfigureAwait(false);
                return new TranscriptProcessingResult(result.Transcript, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.CommandModeSucceeded, Invocation: invocation), result.Prompt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new TranscriptProcessingResult(selectedText, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.CommandModeFailedFallback, Invocation: invocation), "");
            }
        }

        if (TranscriptCommands.FindMatchingMacro(trimmed, macros) is { } macro)
        {
            return new TranscriptProcessingResult(macro.Payload, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.VoiceMacro, macro.Command), "");
        }

        if (preserveExactWording)
        {
            var target = outputLanguage.Trim();
            if (target.Length == 0) return new TranscriptProcessingResult(trimmed, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.PreservedExactWording), "");
            try
            {
                var result = await postProcessing.TranslateVerbatimAsync(trimmed, target, cancellationToken).ConfigureAwait(false);
                return new TranscriptProcessingResult(result.Transcript, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.PreservedExactWordingTranslated), result.Prompt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new TranscriptProcessingResult(trimmed, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.PreservedExactWordingTranslationFailedFallback), "");
            }
        }

        try
        {
            var result = await postProcessing.PostProcessAsync(
                trimmed, context.SummaryForPostProcessing, customVocabulary, customSystemPrompt, outputLanguage, dictationLanguage, contextSummaryProvider, cancellationToken).ConfigureAwait(false);
            return new TranscriptProcessingResult(result.Transcript, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.PostProcessingSucceeded), result.Prompt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new TranscriptProcessingResult(trimmed, new TranscriptProcessingOutcome(TranscriptProcessingOutcomeKind.PostProcessingFailedFallback), "");
        }
    }

    public static string ResolvedSystemPrompt(string customSystemPrompt) =>
        customSystemPrompt.Trim().Length == 0 ? Prompts.DefaultSystemPrompt : customSystemPrompt;
}
