using FreeFlow.Core.Shortcuts;

namespace FreeFlow.Core.Settings;

public sealed class VoiceMacro
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Command { get; set; } = "";
    public string Payload { get; set; } = "";
}

/// <summary>
/// A backup provider used when the primary provider is rate limited (HTTP 429). Its API key is a
/// secret stored under <see cref="SecretKeys.BackupProviderKey"/>, never in settings.json.
/// </summary>
public sealed class BackupProvider
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>OpenAI-compatible base URL for audio/transcriptions; empty = not used for transcription.</summary>
    public string TranscriptionBaseUrl { get; set; } = "";
    public string TranscriptionModel { get; set; } = "";

    /// <summary>OpenAI-compatible base URL for chat/completions (cleanup, Edit Mode, context); empty = not used for those.</summary>
    public string ChatBaseUrl { get; set; } = "";
    public string ChatModel { get; set; } = "";

    public bool HandlesTranscription => TranscriptionBaseUrl.Trim().Length != 0;
    public bool HandlesChat => ChatBaseUrl.Trim().Length != 0;
}

/// <summary>
/// Non-secret user preferences, persisted as JSON. API keys are stored separately and encrypted.
/// Defaults mirror the macOS app's UserDefaults defaults.
/// </summary>
public sealed class AppSettings
{
    public const string DefaultTranscriptionModel = "whisper-large-v3";
    public const string DefaultPostProcessingModel = "openai/gpt-oss-20b";
    public const string DefaultPostProcessingFallbackModel = "qwen/qwen3.8-27b";
    public const string DefaultContextModel = "qwen/qwen3.8-27b";
    public const int DefaultContextScreenshotMaxDimension = 1024;
    public const int DefaultUpdateCheckIntervalHours = 4;
    public static readonly int[] ContextScreenshotDimensionOptions = [1024, 768, 640, 512];

    public static readonly (string Code, string Name)[] TranscriptionLanguageOptions =
    [
        ("", "Auto-detect"), ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"),
        ("it", "Italian"), ("pt", "Portuguese"), ("nl", "Dutch"), ("ru", "Russian"), ("ja", "Japanese"),
        ("ko", "Korean"), ("zh", "Chinese"), ("ar", "Arabic"), ("hi", "Hindi"), ("tr", "Turkish"),
        ("pl", "Polish"), ("uk", "Ukrainian"), ("sv", "Swedish"), ("no", "Norwegian"), ("da", "Danish"),
        ("fi", "Finnish"), ("cs", "Czech"), ("el", "Greek"), ("he", "Hebrew"), ("vi", "Vietnamese"),
        ("th", "Thai"), ("id", "Indonesian"), ("ro", "Romanian"), ("hu", "Hungarian"), ("ca", "Catalan"),
    ];

    public int SchemaVersion { get; set; } = 1;
    public bool HasCompletedSetup { get; set; }
    public string ApiBaseUrl { get; set; } = Services.ProviderUrls.DefaultBaseUrl;
    public string TranscriptionApiUrl { get; set; } = "";
    public string TranscriptionModel { get; set; } = DefaultTranscriptionModel;
    public string PostProcessingModel { get; set; } = DefaultPostProcessingModel;
    public string PostProcessingFallbackModel { get; set; } = DefaultPostProcessingFallbackModel;
    public string ContextModel { get; set; } = DefaultContextModel;

    public ShortcutBinding HoldShortcut { get; set; } = ShortcutBinding.DefaultHold;
    public ShortcutBinding ToggleShortcut { get; set; } = ShortcutBinding.DefaultToggle;
    public ShortcutBinding CopyAgainShortcut { get; set; } = ShortcutBinding.Disabled;
    public ShortcutBinding? SavedHoldCustomShortcut { get; set; }
    public ShortcutBinding? SavedToggleCustomShortcut { get; set; }
    public ShortcutBinding? SavedCopyAgainCustomShortcut { get; set; }

    public bool CommandModeEnabled { get; set; }
    public CommandModeStyle CommandModeStyle { get; set; } = CommandModeStyle.Automatic;
    public CommandModeManualModifier CommandModeManualModifier { get; set; } = CommandModeManualModifier.Alt;

    public string CustomVocabulary { get; set; } = "";
    public string TranscriptionLanguage { get; set; } = "";
    public string CustomSystemPrompt { get; set; } = "";
    public string CustomContextPrompt { get; set; } = "";
    public string CustomSystemPromptLastModified { get; set; } = "";
    public string CustomContextPromptLastModified { get; set; } = "";
    public bool ContextCaptureEnabled { get; set; } = true;
    public bool InstructionExecutionGuardEnabled { get; set; } = true;
    public bool DesktopScreenshotFallbackEnabled { get; set; } = true;
    public int ContextScreenshotMaxDimension { get; set; } = DefaultContextScreenshotMaxDimension;
    public string OutputLanguage { get; set; } = "";
    public double ShortcutStartDelay { get; set; }
    public bool DoubleTapToToggleEnabled { get; set; }
    public bool RealtimeStreamingEnabled { get; set; }
    public string RealtimeStreamingModel { get; set; } = "";
    public bool DictationAudioInterruptionEnabled { get; set; }
    public bool OriginalFieldInsertionEnabled { get; set; }
    public bool PreserveClipboard { get; set; } = true;
    public bool PreserveExactWording { get; set; }
    public ShortcutCleanupPreference HoldShortcutCleanupPreference { get; set; } = ShortcutCleanupPreference.Inherit;
    public ShortcutCleanupPreference ToggleShortcutCleanupPreference { get; set; } = ShortcutCleanupPreference.Inherit;
    public bool KeepDictationInClipboardHistory { get; set; }
    public bool PressEnterVoiceCommandEnabled { get; set; } = true;
    public bool AlertSoundsEnabled { get; set; } = true;
    public double SoundVolume { get; set; } = 1.0;
    public List<VoiceMacro> VoiceMacros { get; set; } = [];

    /// <summary>Tried in order when the primary provider is rate limited. Empty = failover off.</summary>
    public List<BackupProvider> BackupProviders { get; set; } = [];

    /// <summary>Look for new versions while running. Updates are only installed when the user asks.</summary>
    public bool AutomaticUpdateChecks { get; set; } = true;
    public int UpdateCheckIntervalHours { get; set; } = DefaultUpdateCheckIntervalHours;
    public string SkippedUpdateVersion { get; set; } = "";
    public string SelectedMicrophoneId { get; set; } = "";
    public bool ShowRecordingTimer { get; set; }

    /// <summary>Request timeouts; zero or negative means the 20-second default.</summary>
    public double TranscriptionTimeoutSeconds { get; set; }
    public double PostProcessingTimeoutSeconds { get; set; }
    public double ContextRequestTimeoutSeconds { get; set; }

    public static double EffectiveTimeout(double value) => value > 0 && double.IsFinite(value) ? Math.Min(value, 600) : 20;

    /// <summary>Clamps values loaded from disk so a hand-edited file cannot break the app.</summary>
    public void Normalize()
    {
        ApiBaseUrl = string.IsNullOrWhiteSpace(ApiBaseUrl) ? Services.ProviderUrls.DefaultBaseUrl : ApiBaseUrl.Trim();
        TranscriptionApiUrl = (TranscriptionApiUrl ?? "").Trim();
        TranscriptionModel = string.IsNullOrWhiteSpace(TranscriptionModel) ? DefaultTranscriptionModel : TranscriptionModel.Trim();
        PostProcessingModel = string.IsNullOrWhiteSpace(PostProcessingModel) ? DefaultPostProcessingModel : PostProcessingModel.Trim();
        PostProcessingFallbackModel = string.IsNullOrWhiteSpace(PostProcessingFallbackModel) ? DefaultPostProcessingFallbackModel : PostProcessingFallbackModel.Trim();
        ContextModel = string.IsNullOrWhiteSpace(ContextModel) ? DefaultContextModel : ContextModel.Trim();
        PostProcessingModel = ModelConfiguration.MigrateGroqSelection(PostProcessingModel, ApiBaseUrl) ?? PostProcessingModel;
        PostProcessingFallbackModel = ModelConfiguration.MigrateGroqSelection(PostProcessingFallbackModel, ApiBaseUrl) ?? PostProcessingFallbackModel;
        ContextModel = ModelConfiguration.MigrateGroqSelection(ContextModel, ApiBaseUrl) ?? ContextModel;
        HoldShortcut = (HoldShortcut ?? ShortcutBinding.DefaultHold).NormalizedForStorageMigration();
        ToggleShortcut = (ToggleShortcut ?? ShortcutBinding.DefaultToggle).NormalizedForStorageMigration();
        CopyAgainShortcut = (CopyAgainShortcut ?? ShortcutBinding.Disabled).NormalizedForStorageMigration();
        CustomVocabulary ??= "";
        CustomSystemPrompt ??= "";
        CustomContextPrompt ??= "";
        CustomSystemPromptLastModified ??= "";
        CustomContextPromptLastModified ??= "";
        OutputLanguage = (OutputLanguage ?? "").Trim();
        RealtimeStreamingModel ??= "";
        SelectedMicrophoneId ??= "";
        TranscriptionLanguage = TranscriptionLanguageOptions.Any(o => o.Code == (TranscriptionLanguage ?? "").Trim())
            ? (TranscriptionLanguage ?? "").Trim()
            : "";
        if (!ContextScreenshotDimensionOptions.Contains(ContextScreenshotMaxDimension)) ContextScreenshotMaxDimension = DefaultContextScreenshotMaxDimension;
        if (!double.IsFinite(ShortcutStartDelay) || ShortcutStartDelay < 0) ShortcutStartDelay = 0;
        ShortcutStartDelay = Math.Min(ShortcutStartDelay, 2);
        if (!double.IsFinite(SoundVolume)) SoundVolume = 1;
        SoundVolume = Math.Clamp(SoundVolume, 0, 1);
        UpdateCheckIntervalHours = Math.Clamp(UpdateCheckIntervalHours, 1, 168);
        SkippedUpdateVersion ??= "";
        VoiceMacros = (VoiceMacros ?? []).Where(m => m is not null).ToList();
        BackupProviders = (BackupProviders ?? []).Where(b => b is not null).ToList();
        foreach (var backup in BackupProviders)
        {
            backup.Name = (backup.Name ?? "").Trim();
            backup.TranscriptionBaseUrl = (backup.TranscriptionBaseUrl ?? "").Trim();
            backup.TranscriptionModel = (backup.TranscriptionModel ?? "").Trim();
            backup.ChatBaseUrl = (backup.ChatBaseUrl ?? "").Trim();
            backup.ChatModel = (backup.ChatModel ?? "").Trim();
        }
        foreach (var macro in VoiceMacros)
        {
            macro.Command ??= "";
            macro.Payload ??= "";
        }
    }

    public string DictationLanguageName =>
        TranscriptionLanguageOptions.FirstOrDefault(o => o.Code == TranscriptionLanguage && o.Code.Length != 0).Name ?? "";
}
