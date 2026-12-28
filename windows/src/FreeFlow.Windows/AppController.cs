using System.Diagnostics;
using System.Net.NetworkInformation;
using FreeFlow.Core;
using FreeFlow.Core.History;
using FreeFlow.Core.Pipeline;
using FreeFlow.Core.Services;
using FreeFlow.Core.Settings;
using FreeFlow.Core.Shortcuts;
using FreeFlow.Windows.Platform;
using FreeFlow.Windows.UI;

namespace FreeFlow.Windows;

/// <summary>
/// The dictation pipeline: shortcut → record → transcribe → clean up → paste. Port of the
/// orchestration in Sources/AppState.swift. Every member runs on the UI thread unless noted.
/// </summary>
internal sealed class AppController : IDisposable
{
    public const int MaxPipelineHistoryCount = 20;
    private static readonly TimeSpan MinimumRecordingDuration = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PasteAfterShortcutReleaseDelay = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan PressEnterAfterPasteDelay = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan ClipboardRestoreDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SelectionReadTimeout = TimeSpan.FromMilliseconds(800);

    private readonly SettingsStore _store;
    private readonly PipelineHistoryStore _history;
    private readonly LlmCooldownManager _cooldowns;
    private readonly HotkeyManager _hotkeys;
    private readonly AudioRecorder _recorder;
    private readonly ClipboardService _clipboard = new();
    private readonly SoundService _sounds = new();
    private readonly SystemAudioMuter _muter = new();
    private readonly RecordingOverlay _overlay = new();
    private readonly DictationShortcutSessionController _shortcutSession = new();
    private readonly ShortcutCleanupSession _cleanupSession = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<Guid> _retrying = [];
    private readonly FreeFlow.Core.Audio.LiveAudioLevelNormalizer _levelNormalizer = new();

    private AppSettings _settings;
    private string _apiKey;
    private string _transcriptionApiKey;

    // Recording session.
    private int _sessionId;
    private RecordingTriggerMode? _activeMode;
    private bool _isRecording;
    private bool _isTranscribing;
    private ForegroundWindowInfo? _startWindow;
    private bool _activeOriginalFieldInsertion;
    private Task<SessionIntent?> _intentTask = Task.FromResult<SessionIntent?>(SessionIntent.Dictation);
    private bool _intentIsCommand;

    // Pending (delayed / double-tap) shortcut start.
    private RecordingTriggerMode? _pendingStartMode;
    private CancellationTokenSource? _pendingStartCts;
    private ForegroundWindowInfo? _pendingWindow;
    private Task<string?>? _pendingSelection;
    private bool _pendingManualCommand;
    private CancellationTokenSource? _doubleTapCts;

    // Context capture.
    private Task<DictationContext?>? _contextTask;
    private CancellationTokenSource? _contextCts;
    private Task<string?> _selectionTask = Task.FromResult<string?>(null);
    private volatile int _contextGeneration;

    // Transcription.
    private CancellationTokenSource? _transcriptionCts;
    private RealtimeTranscriptionService? _realtime;
    private string? _transcribingAudioFile;

    // Insertion target generation: a newer session invalidates older pending insertions.
    private int _insertionGeneration;

    // Read from the keyboard-hook thread.
    private volatile bool _escapeHandledFlag;

    private string _status = "Ready";

    /// <param name="testInputPcm">End-to-end test mode only: audio to use instead of the microphone.</param>
    public AppController(SettingsStore store, byte[]? testInputPcm = null)
    {
        _recorder = new AudioRecorder { TestInputPcm = testInputPcm };
        _store = store;
        _settings = store.LoadSettings();
        _apiKey = store.GetSecret(SecretKeys.ApiKey);
        _transcriptionApiKey = store.GetSecret(SecretKeys.TranscriptionApiKey);
        _history = new PipelineHistoryStore(store.DirectoryPath, new DpapiProtector());
        _cooldowns = new LlmCooldownManager(store);
        _hotkeys = new HotkeyManager(SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext());
        _hotkeys.ShortcutTriggered += HandleShortcutEvent;
        _hotkeys.EscapePressed += HandleEscape;
        _hotkeys.EscapeShouldBeHandled = () => _escapeHandledFlag;
        _overlay.StopRequested += () =>
        {
            if (_isRecording && _activeMode == RecordingTriggerMode.Toggle) StopAndTranscribe();
        };
        _recorder.LevelAvailable += rms =>
        {
            // Raised on the capture thread; the normalizer is only touched there.
            var level = _levelNormalizer.NormalizedLevel(rms);
            if (_overlay.IsHandleCreated && !_overlay.IsDisposed) _overlay.BeginInvoke(() => _overlay.UpdateLevel(level));
        };
        try
        {
            _history.Trim(MaxPipelineHistoryCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // A damaged history file must not stop the app; it is quarantined/replaced on next write.
        }
    }

    public event Action? StateChanged;
    public event Action? HistoryChanged;

    public AppSettings Settings => _settings;
    public string ApiKey => _apiKey;
    public string TranscriptionApiKey => _transcriptionApiKey;

    /// <summary>The stored API key of a backup provider ("" when none).</summary>
    public string BackupProviderKey(Guid id) => _store.GetSecret(SecretKeys.BackupProviderKey(id));
    public bool HasApiKey => _apiKey.Length != 0;
    public bool IsRecording => _isRecording;
    public bool IsTranscribing => _isTranscribing;
    public string Status => _status;
    public string? ErrorMessage { get; private set; }
    public string LastTranscript { get; private set; } = "";
    public HotkeyManager Hotkeys => _hotkeys;
    public bool IsRetryingAny => _retrying.Count != 0;
    public bool IsRetrying(Guid id) => _retrying.Contains(id);

    public IReadOnlyList<PipelineHistoryItem> LoadHistory()
    {
        try
        {
            return _history.LoadAll();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    public byte[]? LoadHistoryAudio(string fileName) => _history.LoadAudio(fileName);

    public void Start()
    {
        _overlay.CreateControl();
        _ = _overlay.Handle; // Create the native window on the UI thread now.
        RestartHotkeys();
    }

    // MARK: Settings

    /// <summary>Remembers the update version the user chose to skip.</summary>
    public void SetSkippedUpdateVersion(string version)
    {
        _settings.SkippedUpdateVersion = version;
        _store.SaveSettings(_settings);
    }

    /// <param name="backupKeys">New API keys for backup providers, by provider id; omitted ids keep their stored key.</param>
    public void ApplySettings(AppSettings settings, string apiKey, string transcriptionApiKey, IReadOnlyDictionary<Guid, string>? backupKeys = null)
    {
        settings.Normalize();
        if (!settings.ContextCaptureEnabled && _settings.ContextCaptureEnabled) InvalidateContext();
        var removedBackups = _settings.BackupProviders.Select(b => b.Id).Except(settings.BackupProviders.Select(b => b.Id)).ToList();
        // Save the settings first: if that fails, no backup keys have been changed or deleted yet.
        _store.SaveSettings(settings);
        _settings = settings;
        foreach (var (id, key) in backupKeys ?? new Dictionary<Guid, string>())
        {
            if (settings.BackupProviders.Any(b => b.Id == id)) _store.SetSecret(SecretKeys.BackupProviderKey(id), key.Trim());
        }

        foreach (var id in removedBackups) _store.SetSecret(SecretKeys.BackupProviderKey(id), "");
        if (apiKey != _apiKey)
        {
            _store.SetSecret(SecretKeys.ApiKey, apiKey);
            _apiKey = apiKey;
        }

        if (transcriptionApiKey != _transcriptionApiKey)
        {
            _store.SetSecret(SecretKeys.TranscriptionApiKey, transcriptionApiKey);
            _transcriptionApiKey = transcriptionApiKey;
        }

        RestartHotkeys();
        StateChanged?.Invoke();
    }

    private void RestartHotkeys()
    {
        var permitted = _settings.CommandModeEnabled && _settings.CommandModeStyle == CommandModeStyle.Manual
            ? _settings.CommandModeManualModifier.ShortcutModifier()
            : ShortcutModifiers.None;
        _hotkeys.Start(new ShortcutConfiguration(_settings.HoldShortcut, _settings.ToggleShortcut, _settings.CopyAgainShortcut, permitted));
    }

    // MARK: Shortcut handling

    private TimeSpan Now => _clock.Elapsed;

    private void HandleShortcutEvent(ShortcutEvent shortcutEvent)
    {
        if (shortcutEvent == ShortcutEvent.CopyAgainTriggered)
        {
            PasteLastTranscript();
            return;
        }

        if (_shortcutSession.Handle(shortcutEvent, _isTranscribing, _settings.DoubleTapToToggleEnabled, Now) is { } action)
        {
            PerformShortcutAction(action);
        }
    }

    private void PerformShortcutAction(DictationShortcutAction action)
    {
        _doubleTapCts?.Cancel();
        _doubleTapCts = null;
        switch (action)
        {
            case DictationShortcutAction.Start start:
                ScheduleShortcutStart(start.Mode);
                break;
            case DictationShortcutAction.Stop:
                CancelPendingShortcutStart();
                if (!_isRecording)
                {
                    _shortcutSession.Reset();
                    _cleanupSession.Reset();
                    _activeMode = null;
                    UpdateEscapeFlag();
                    return;
                }

                StopAndTranscribe();
                break;
            case DictationShortcutAction.SwitchedToToggle:
                if (_isRecording)
                {
                    _activeMode = RecordingTriggerMode.Toggle;
                    _overlay.SetTriggerMode(RecordingTriggerMode.Toggle);
                }
                else if (_pendingStartMode is not null)
                {
                    _pendingStartMode = RecordingTriggerMode.Toggle;
                    if (_pendingStartCts is null)
                    {
                        // A double tap paused this start; the second press confirms it.
                        _pendingStartMode = null;
                        StartRecording(RecordingTriggerMode.Toggle, ShortcutCleanupSessionOrigin.ToggleShortcut);
                    }
                }

                UpdateEscapeFlag();
                break;
            case DictationShortcutAction.AwaitDoubleTap wait:
                // A tap shorter than the start delay must not record unless a second press confirms it.
                _pendingStartCts?.Cancel();
                _pendingStartCts = null;
                var cts = new CancellationTokenSource();
                _doubleTapCts = cts;
                _ = AfterDelay(wait.Window, cts.Token, () =>
                {
                    if (_shortcutSession.HandleDoubleTapTimeout() is { } timeoutAction) PerformShortcutAction(timeoutAction);
                });
                break;
        }
    }

    private void HandleEscape()
    {
        if (_isTranscribing)
        {
            CancelTranscription();
        }
        else if (_pendingStartMode == RecordingTriggerMode.Toggle || _activeMode == RecordingTriggerMode.Toggle)
        {
            CancelToggleSession();
        }
    }

    private void UpdateEscapeFlag() =>
        _escapeHandledFlag = _isTranscribing || _pendingStartMode == RecordingTriggerMode.Toggle || _activeMode == RecordingTriggerMode.Toggle;

    /// <summary>Menu / tray: start or stop a toggle recording.</summary>
    public void ToggleRecording()
    {
        CancelPendingShortcutStart();
        if (_isRecording)
        {
            StopAndTranscribe();
        }
        else
        {
            _shortcutSession.BeginManual(RecordingTriggerMode.Toggle);
            StartRecording(RecordingTriggerMode.Toggle, ShortcutCleanupSessionOrigin.Menu);
        }
    }

    private void ScheduleShortcutStart(RecordingTriggerMode mode)
    {
        _insertionGeneration++;
        CancelPendingShortcutStart(resetMode: false);
        // Snapshot the target app at the moment of the press, before any delay.
        _pendingWindow = ForegroundContext.Capture();
        _pendingSelection = StartSelectionRead(_pendingWindow);
        _pendingManualCommand = _hotkeys.CurrentPressedModifiers.HasFlag(_settings.CommandModeManualModifier.ShortcutModifier());
        _pendingStartMode = mode;
        UpdateEscapeFlag();
        var delay = _settings.ShortcutStartDelay;
        if (delay <= 0)
        {
            _pendingStartMode = null;
            StartRecording(mode, ShortcutCleanupSession.OriginFor(mode));
            return;
        }

        var cts = new CancellationTokenSource();
        _pendingStartCts = cts;
        _ = AfterDelay(TimeSpan.FromSeconds(delay), cts.Token, () =>
        {
            if (_pendingStartMode is not { } pendingMode) return;
            _pendingStartCts = null;
            _pendingStartMode = null;
            StartRecording(pendingMode, ShortcutCleanupSession.OriginFor(pendingMode));
        });
    }

    private void CancelPendingShortcutStart(bool resetMode = true)
    {
        _pendingStartCts?.Cancel();
        _pendingStartCts = null;
        _pendingWindow = null;
        _pendingSelection = null;
        _pendingManualCommand = false;
        if (resetMode) _pendingStartMode = null;
        UpdateEscapeFlag();
    }

    /// <summary>Reads the selection only when Edit Mode or context capture needs it.</summary>
    private Task<string?> StartSelectionRead(ForegroundWindowInfo? window)
    {
        if (window is null || ForegroundContext.IsOwnProcess(window)) return Task.FromResult<string?>(null);
        if (!_settings.CommandModeEnabled && !_settings.ContextCaptureEnabled) return Task.FromResult<string?>(null);
        return ForegroundContext.SelectedTextAsync(SelectionReadTimeout);
    }

    // MARK: Recording

    private void StartRecording(RecordingTriggerMode mode, ShortcutCleanupSessionOrigin origin)
    {
        if (_isRecording || _isTranscribing) return;
        _cleanupSession.Reset();
        var window = _pendingWindow ?? ForegroundContext.Capture();
        var selection = _pendingSelection ?? StartSelectionRead(window);
        var manualRequested = _pendingWindow is null
            ? _hotkeys.CurrentPressedModifiers.HasFlag(_settings.CommandModeManualModifier.ShortcutModifier())
            : _pendingManualCommand;
        CancelPendingShortcutStart();

        if (!HasApiKey)
        {
            _shortcutSession.Reset();
            ShowError("Add your API key in FreeFlow settings first.", "API key required");
            return;
        }

        if (_settings.CommandModeEnabled && _settings.CommandModeStyle == CommandModeStyle.Manual && !ManualBindingIsModifier(mode)
            && ShortcutRules.ManualModifierCollisionMessage(_settings.CommandModeManualModifier, _settings.HoldShortcut, _settings.ToggleShortcut, _settings.CopyAgainShortcut) is { } collision)
        {
            RejectSession(collision, "Fix Edit Mode modifier");
            return;
        }

        var sessionId = ++_sessionId;
        _insertionGeneration++;
        _activeMode = mode;
        _startWindow = window;
        _activeOriginalFieldInsertion = _settings.OriginalFieldInsertionEnabled && window is not null && !ForegroundContext.IsOwnProcess(window);
        _selectionTask = selection;
        _intentIsCommand = false;
        _intentTask = Task.FromResult<SessionIntent?>(SessionIntent.Dictation);
        _cleanupSession.Start(origin, _settings.PreserveExactWording, _settings.HoldShortcutCleanupPreference, _settings.ToggleShortcutCleanupPreference);
        ErrorMessage = null;
        _isRecording = true;
        SetStatus("Starting...");
        UpdateEscapeFlag();

        var initTimerCts = new CancellationTokenSource();
        _ = AfterDelay(TimeSpan.FromMilliseconds(200), initTimerCts.Token, () =>
        {
            if (_sessionId == sessionId && _isRecording && _overlay.State == OverlayState.Hidden)
            {
                _overlay.ShowInitializing(_activeMode ?? mode, _intentIsCommand);
            }
        });

        if (_settings.DictationAudioInterruptionEnabled) _muter.MuteIfNeeded();
        StartRealtimeIfEnabled();
        _ = BeginCaptureAsync(sessionId, mode, initTimerCts);
        // Resolved after capture has begun so a synchronous rejection can cancel the recorder.
        _intentTask = ResolveIntentAsync(sessionId, mode, selection, manualRequested);
    }

    private bool ManualBindingIsModifier(RecordingTriggerMode mode)
    {
        var binding = mode == RecordingTriggerMode.Toggle ? _settings.ToggleShortcut : _settings.HoldShortcut;
        return binding.Kind == ShortcutBindingKind.ModifierKey
            && ShortcutBinding.ModifierForKeyCode(binding.KeyCode) == _settings.CommandModeManualModifier.ShortcutModifier();
    }

    private async Task BeginCaptureAsync(int sessionId, RecordingTriggerMode mode, CancellationTokenSource initTimer)
    {
        _levelNormalizer.Reset(); // The capture thread is not running yet.
        try
        {
            await _recorder.StartAsync(_settings.SelectedMicrophoneId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            initTimer.Cancel();
            if (_sessionId == sessionId && _isRecording) HandleRecordingFailure("Failed to start recording: " + ex.Message);
            return;
        }

        initTimer.Cancel();
        if (_sessionId != sessionId || !_isRecording)
        {
            // The session ended while the microphone was opening: make sure it is closed again.
            if (!_isRecording && !_isTranscribing) _recorder.Cancel();
            return;
        }

        SetStatus("Recording...");
        _overlay.ShowRecording(_activeMode ?? mode, _intentIsCommand, _settings.ShowRecordingTimer);
        PlaySound(AlertSound.Start);
        if (_settings.ContextCaptureEnabled) StartContextCapture();
    }

    private void HandleRecordingFailure(string message)
    {
        _recorder.Cancel();
        TearDownRealtime();
        InvalidateContext();
        _muter.RestoreIfNeeded();
        _isRecording = false;
        _activeMode = null;
        _cleanupSession.Reset();
        _shortcutSession.Reset();
        _startWindow = null;
        UpdateEscapeFlag();
        ShowError(message, "Error");
    }

    private async Task<SessionIntent?> ResolveIntentAsync(int sessionId, RecordingTriggerMode mode, Task<string?> selection, bool manualRequested)
    {
        if (!_settings.CommandModeEnabled) return SessionIntent.Dictation;
        if (_settings.CommandModeStyle == CommandModeStyle.Manual && (ManualBindingIsModifier(mode) || !manualRequested))
        {
            return SessionIntent.Dictation;
        }

        var raw = await selection.ConfigureAwait(true) ?? "";
        var hasSelection = raw.Trim().Length != 0;
        SessionIntent? intent = _settings.CommandModeStyle switch
        {
            CommandModeStyle.Automatic => hasSelection ? SessionIntent.Command(CommandInvocation.Automatic, raw) : SessionIntent.Dictation,
            _ => hasSelection ? SessionIntent.Command(CommandInvocation.Manual, raw) : null,
        };

        if (_sessionId != sessionId) return intent;
        if (intent is null)
        {
            // Manual Edit Mode was requested without a selection: abandon this recording.
            // (If it already stopped, TranscribeAsync sees the null intent and rejects it there.)
            if (_isRecording)
            {
                AbortRecordingSilently();
                RejectSession("Select text to transform first.", "Select text to transform first");
            }

            return null;
        }

        if (intent.IsCommandMode && _isRecording)
        {
            _intentIsCommand = true;
            if (_overlay.State == OverlayState.Recording) _overlay.ShowRecording(_activeMode ?? mode, true, _settings.ShowRecordingTimer);
        }

        return intent;
    }

    private void AbortRecordingSilently()
    {
        _recorder.Cancel();
        TearDownRealtime();
        InvalidateContext();
        _muter.RestoreIfNeeded();
        _isRecording = false;
        _activeMode = null;
        _overlay.Dismiss();
    }

    private void RejectSession(string message, string status)
    {
        _activeMode = null;
        _cleanupSession.Reset();
        _shortcutSession.Reset();
        _startWindow = null;
        CancelPendingShortcutStart();
        ErrorMessage = message;
        SetStatus(status);
        PlaySound(AlertSound.Error);
        _overlay.ShowError(message, TimeSpan.FromSeconds(2));
        ScheduleReadyReset(TimeSpan.FromSeconds(2), status);
    }

    private void CancelToggleSession()
    {
        if (_pendingStartMode != RecordingTriggerMode.Toggle && _activeMode != RecordingTriggerMode.Toggle) return;
        _insertionGeneration++;
        CancelPendingShortcutStart();
        _shortcutSession.Reset();
        _cleanupSession.Reset();
        _activeMode = null;
        _startWindow = null;
        _sessionId++;
        _isRecording = false;
        _recorder.Cancel();
        TearDownRealtime();
        InvalidateContext();
        _muter.RestoreIfNeeded();
        ErrorMessage = null;
        _overlay.Dismiss();
        SetStatus("Cancelled");
        UpdateEscapeFlag();
        ScheduleReadyReset(TimeSpan.FromSeconds(2), "Cancelled");
    }

    private void CancelTranscription()
    {
        if (!_isTranscribing) return;
        _insertionGeneration++;
        _transcriptionCts?.Cancel();
        _transcriptionCts = null;
        InvalidateContext();
        _shortcutSession.Reset();
        _cleanupSession.Reset();
        _activeMode = null;
        _isRecording = false;
        _isTranscribing = false;
        ErrorMessage = null;
        _overlay.Dismiss();
        if (_transcribingAudioFile is { } audio)
        {
            _history.DeleteAudioFile(audio);
            _transcribingAudioFile = null;
        }

        SetStatus("Cancelled");
        UpdateEscapeFlag();
        ScheduleReadyReset(TimeSpan.FromSeconds(2), "Cancelled");
    }

    // MARK: Realtime

    private void StartRealtimeIfEnabled()
    {
        if (!_settings.RealtimeStreamingEnabled) return;
        var baseUrl = ResolvedTranscriptionBaseUrl.Trim();
        if (baseUrl.Length == 0) return;
        var service = new RealtimeTranscriptionService(new RealtimeTranscriptionService.Configuration(
            baseUrl, ResolvedTranscriptionApiKey, _settings.RealtimeStreamingModel.Trim(), ResolvedTranscriptionLanguage));
        try
        {
            service.Start();
        }
        catch (RealtimeTranscriptionException)
        {
            service.Dispose();
            return;
        }

        _realtime = service;
        var resampler = new FreeFlow.Core.Audio.Pcm16Resampler(AudioRecorder.SampleRate, 24000);
        _recorder.SamplesAvailable += Forward;
        _detachRealtime = () => _recorder.SamplesAvailable -= Forward;

        void Forward(byte[] pcm) => service.AppendPcm16(resampler.Process(pcm));
    }

    private Action? _detachRealtime;

    private void DetachRealtimeSamples()
    {
        _detachRealtime?.Invoke();
        _detachRealtime = null;
    }

    private void TearDownRealtime()
    {
        DetachRealtimeSamples();
        _realtime?.Dispose();
        _realtime = null;
    }

    // MARK: Context

    private void StartContextCapture()
    {
        if (!_settings.ContextCaptureEnabled) return;
        _contextCts?.Cancel();
        var cts = new CancellationTokenSource();
        _contextCts = cts;
        var generation = _contextGeneration;
        var window = _startWindow;
        var selection = _selectionTask;
        var settings = _settings;
        var providers = MakeContextProviders(settings);
        var backupNote = new BackupNote();
        _contextBackupNote = backupNote;
        _contextTask = Task.Run(async () =>
        {
            try
            {
                if (window is null || ForegroundContext.IsOwnProcess(window)) return null;
                var snapshot = await ForegroundContext.CollectAsync(window, selection, settings.ContextScreenshotMaxDimension, settings.DesktopScreenshotFallbackEnabled, cts.Token).ConfigureAwait(false);
                var (context, backupLabel) = await ContextFailover.InferAsync(providers, snapshot, cts.Token).ConfigureAwait(false);
                backupNote.Label = backupLabel;
                return generation == _contextGeneration && !cts.IsCancellationRequested ? context : null;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }, cts.Token);
    }

    /// <summary>Which backup (if any) answered a background request; written off the UI thread.</summary>
    private sealed class BackupNote
    {
        private volatile string? _label;

        public string? Label
        {
            get => _label;
            set => _label = value;
        }
    }

    private BackupNote? _contextBackupNote;

    private void InvalidateContext()
    {
        _contextCts?.Cancel();
        _contextCts = null;
        _contextTask = null;
        _contextGeneration++;
    }

    private async Task<DictationContext> ContextForTranscriptionAsync(Task<DictationContext?>? task, int generation, ForegroundWindowInfo? window)
    {
        if (!_settings.ContextCaptureEnabled || generation != _contextGeneration) return DisabledContext();
        DictationContext? context = null;
        if (task is not null)
        {
            try
            {
                context = await task.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Cancelled or failed capture: continue with text-only cleanup rather than losing the dictation.
                context = null;
            }
        }

        if (!_settings.ContextCaptureEnabled || generation != _contextGeneration) return DisabledContext();
        return context ?? FallbackContextAtStop(window);
    }

    private static DictationContext DisabledContext() => DictationContext.Disabled();

    private DictationContext FallbackContextAtStop(ForegroundWindowInfo? window) => new(
        window?.AppName,
        window?.ProcessName,
        window?.WindowTitle,
        null,
        "Could not refresh app context at stop time; using text-only post-processing.",
        ResolvedContextPrompt(),
        null,
        null,
        null,
        "No app context captured before stop");

    private string ResolvedContextPrompt()
    {
        var trimmed = _settings.CustomContextPrompt.Trim();
        return trimmed.Length == 0 ? Prompts.DefaultContextPrompt : trimmed;
    }

    // MARK: Stop and transcribe

    private void StopAndTranscribe()
    {
        CancelPendingShortcutStart();
        _shortcutSession.Reset();
        var preserveExactWording = _cleanupSession.PreserveExactWording ?? _settings.PreserveExactWording;
        _cleanupSession.Reset();
        var target = _startWindow;
        var useOriginalField = _activeOriginalFieldInsertion;
        _activeOriginalFieldInsertion = false;
        _activeMode = null;
        _startWindow = null;
        var intentTask = _intentTask;
        _intentTask = Task.FromResult<SessionIntent?>(SessionIntent.Dictation);
        var contextGeneration = _contextGeneration;
        var contextTask = _contextTask;
        _contextTask = null;
        var contextBackupNote = _contextBackupNote;
        _contextBackupNote = null;
        _isRecording = false;
        _muter.RestoreIfNeeded();
        _isTranscribing = true;
        ErrorMessage = null;
        SetStatus("Preparing audio...");
        UpdateEscapeFlag();
        PlaySound(AlertSound.Stop);
        _overlay.ShowTranscribing();
        var realtime = _realtime;
        _realtime = null;
        var cts = new CancellationTokenSource();
        _transcriptionCts?.Cancel();
        _transcriptionCts = cts;
        var insertionGeneration = ++_insertionGeneration;
        _ = TranscribeAsync(new StopSession(preserveExactWording, target, useOriginalField, intentTask, contextTask, contextGeneration, realtime, insertionGeneration, contextBackupNote), cts);
    }

    private sealed record StopSession(
        bool PreserveExactWording,
        ForegroundWindowInfo? Target,
        bool UseOriginalField,
        Task<SessionIntent?> IntentTask,
        Task<DictationContext?>? ContextTask,
        int ContextGeneration,
        RealtimeTranscriptionService? Realtime,
        int InsertionGeneration,
        BackupNote? ContextBackup);

    private async Task TranscribeAsync(StopSession session, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        string? audioFileName = null;
        SessionIntent intent = SessionIntent.Dictation;
        try
        {
            var recording = await _recorder.StopAsync().ConfigureAwait(true);
            DetachRealtimeSamples();
            if (ct.IsCancellationRequested) return;
            if (recording is null)
            {
                FinishWithError("No audio recorded", showOverlay: true);
                return;
            }

            if (recording.Duration < MinimumRecordingDuration)
            {
                _isTranscribing = false;
                UpdateEscapeFlag();
                _overlay.Dismiss();
                SetStatus("Recording too short");
                ScheduleReadyReset(TimeSpan.FromSeconds(2), "Recording too short");
                return;
            }

            if (recording.IsDigitalSilence)
            {
                FinishWithError("The microphone sent only silence. Check Windows Settings › Privacy › Microphone and the selected microphone.", showOverlay: true);
                return;
            }

            var wav = recording.ToWav();
            try
            {
                audioFileName = _history.SaveAudio(wav);
                _transcribingAudioFile = audioFileName;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                audioFileName = null; // Retry will be unavailable for this run; transcription still proceeds.
            }

            if (await session.IntentTask.ConfigureAwait(true) is not { } resolvedIntent)
            {
                if (audioFileName is not null) _history.DeleteAudioFile(audioFileName);
                _transcribingAudioFile = null;
                _isTranscribing = false;
                UpdateEscapeFlag();
                _overlay.Dismiss();
                RejectSession("Select text to transform first.", "Select text to transform first");
                return;
            }

            intent = resolvedIntent;
            SetStatus("Transcribing...");
            var transcriber = MakeTranscriber();
            var (raw, transcriptionBackup) = await ResolveRawTranscriptAsync(session.Realtime, transcriber, wav, TimeSpan.FromSeconds(AppSettings.EffectiveTimeout(_settings.TranscriptionTimeoutSeconds)), ct).ConfigureAwait(true);
            var parsed = TranscriptCommands.Parse(raw, _settings.PressEnterVoiceCommandEnabled);
            ct.ThrowIfCancellationRequested();
            var bootstrap = parsed.Transcript.Trim();
            if (bootstrap.Length != 0) LastTranscript = bootstrap;

            var context = await ContextForTranscriptionAsync(session.ContextTask, session.ContextGeneration, session.Target).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            var settings = _settings;
            var generation = session.ContextGeneration;
            var postProcessing = MakePostProcessor();
            var result = await TranscriptProcessor.ProcessAsync(
                parsed.Transcript,
                intent,
                context,
                postProcessing,
                settings.VoiceMacros,
                settings.CustomVocabulary,
                settings.CustomSystemPrompt,
                settings.OutputLanguage,
                settings.DictationLanguageName,
                session.PreserveExactWording,
                () => _settings.ContextCaptureEnabled && generation == _contextGeneration ? context.SummaryForPostProcessing : "",
                ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (!_isTranscribing) return;

            var contextValid = _settings.ContextCaptureEnabled && generation == _contextGeneration;
            var publishedContext = contextValid ? context : DisabledContext();
            var prompt = contextValid ? result.Prompt : "";
            var finalTranscript = result.FinalTranscript.Trim();
            var backupNote = BackupUsageNote(transcriptionBackup, contextValid ? session.ContextBackup?.Label : null, postProcessing.LastBackupLabel);
            var processingStatus = TranscriptProcessingOutcome.StatusMessage(result.Outcome, parsed) + (backupNote is null ? "" : "; " + backupNote);
            RecordHistory(parsed.Transcript, finalTranscript, prompt, publishedContext, processingStatus, intent, audioFileName, "Done");
            _transcriptionCts = null;
            _transcribingAudioFile = null;
            LastTranscript = finalTranscript;
            _isTranscribing = false;
            UpdateEscapeFlag();

            var completion = _settings.PreserveClipboard ? "Pasted at cursor!" : "Copied to clipboard!";
            const string enterOnly = "Pressed Enter";
            if (finalTranscript.Length == 0)
            {
                _overlay.Dismiss();
                SetStatus(parsed.ShouldPressEnterAfterPaste ? enterOnly : "Nothing to transcribe");
                if (parsed.ShouldPressEnterAfterPaste)
                {
                    await PressEnterWhenReleasedAsync(session).ConfigureAwait(true);
                }
            }
            else
            {
                if (result.Outcome.IsRawFallback)
                {
                    _overlay.ShowError(result.Outcome.StatusMessage(), TimeSpan.FromSeconds(2.5));
                }
                else if (backupNote is not null)
                {
                    _overlay.ShowNotice(backupNote, TimeSpan.FromSeconds(2.5));
                }
                else
                {
                    _overlay.Dismiss();
                }

                SetStatus(completion);
                await InsertTranscriptAsync(finalTranscript, session, parsed.ShouldPressEnterAfterPaste).ConfigureAwait(true);
            }

            ScheduleReadyReset(TimeSpan.FromSeconds(3), completion, "Nothing to transcribe", enterOnly);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled by the user (Escape): state was already reset.
        }
        catch (Exception ex)
        {
            // Any failure must return the app to a usable state.
            if (!_isTranscribing || ct.IsCancellationRequested) return;
            var context = await ContextForTranscriptionAsync(session.ContextTask, session.ContextGeneration, session.Target).ConfigureAwait(true);
            var message = TranscriptionErrorPresentation.Message(ex, NetworkInterface.GetIsNetworkAvailable());
            RecordHistory("", "", "", context, "Error: " + ex.Message, intent, audioFileName, "Error");
            _transcriptionCts = null;
            _transcribingAudioFile = null;
            FinishWithError(message, showOverlay: true);
        }
        finally
        {
            session.Realtime?.Dispose();
        }
    }

    private void FinishWithError(string message, bool showOverlay)
    {
        _isTranscribing = false;
        UpdateEscapeFlag();
        ShowError(message, "Error", showOverlay);
    }

    private void ShowError(string message, string status, bool showOverlay = true)
    {
        ErrorMessage = message;
        SetStatus(status);
        if (showOverlay) _overlay.ShowError(message, TimeSpan.FromSeconds(4));
        PlaySound(AlertSound.Error);
    }

    /// <returns>The transcript, and the backup provider's label when a backup produced it.</returns>
    private static async Task<(string Text, string? BackupLabel)> ResolveRawTranscriptAsync(RealtimeTranscriptionService? realtime, FailoverTranscriber transcriber, byte[] wav, TimeSpan realtimeTimeout, CancellationToken ct)
    {
        if (realtime is not null)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return (await realtime.CommitAndAwaitFinalAsync(ct, realtimeTimeout).ConfigureAwait(true), null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is RealtimeTranscriptionException or OperationCanceledException or System.Net.WebSockets.WebSocketException or IOException)
            {
                ct.ThrowIfCancellationRequested();
            }
        }

        var (text, provider) = await transcriber.TranscribeAsync(wav, "recording.wav", ct).ConfigureAwait(true);
        return (text, provider.IsBackup ? provider.Label : null);
    }

    /// <summary>"Used backup provider — transcription: X; cleanup: Y" or null when only the main provider was used.</summary>
    private static string? BackupUsageNote(string? transcription, string? context, string? cleanup)
    {
        var parts = new List<string>();
        if (transcription is not null) parts.Add("transcription: " + transcription);
        if (cleanup is not null) parts.Add("cleanup: " + cleanup);
        if (context is not null) parts.Add("context: " + context);
        return parts.Count == 0 ? null : "Used backup provider — " + string.Join("; ", parts);
    }

    private string ResolvedTranscriptionBaseUrl => _settings.TranscriptionApiUrl.Trim().Length != 0 ? _settings.TranscriptionApiUrl.Trim() : _settings.ApiBaseUrl;

    private string ResolvedTranscriptionApiKey => _transcriptionApiKey.Trim().Length != 0 ? _transcriptionApiKey.Trim() : _apiKey;

    private string? ResolvedTranscriptionLanguage => _settings.TranscriptionLanguage.Trim().Length == 0 ? null : _settings.TranscriptionLanguage.Trim();

    /// <summary>
    /// Usable backups (enabled, and a different service from the main provider and earlier backups), in
    /// order, with their stored keys. Entries without a key are skipped unless they are local servers.
    /// </summary>
    private IEnumerable<(BackupProvider Backup, string Key, string Label)> ActiveBackups(AppSettings settings) =>
        ProviderRoster.UsableBackups(settings)
            .Select(x => (x.Backup, Key: BackupProviderKey(x.Backup.Id), Label: ProviderRoster.DisplayName(x.Backup, x.Index)))
            .Where(x => x.Key.Length != 0 || ProviderRoster.IsLocalOnly(x.Backup));

    /// <summary>Main transcription provider first, then backups that handle transcription.</summary>
    private FailoverTranscriber MakeTranscriber()
    {
        var timeout = AppSettings.EffectiveTimeout(_settings.TranscriptionTimeoutSeconds);
        var providers = new List<TranscriptionProvider>
        {
            new("main provider",
                ProviderRoster.CooldownKey("transcription", ResolvedTranscriptionBaseUrl, _settings.TranscriptionModel),
                new TranscriptionService(ResolvedTranscriptionApiKey, ResolvedTranscriptionBaseUrl, _settings.TranscriptionModel, ResolvedTranscriptionLanguage, timeout),
                IsBackup: false),
        };
        foreach (var (backup, key, label) in ActiveBackups(_settings).Where(b => b.Backup.HandlesTranscription))
        {
            providers.Add(new TranscriptionProvider(
                label,
                ProviderRoster.CooldownKey("transcription", backup.TranscriptionBaseUrl, backup.TranscriptionModel),
                new TranscriptionService(key, backup.TranscriptionBaseUrl, backup.TranscriptionModel, ResolvedTranscriptionLanguage, timeout),
                IsBackup: true));
        }

        return new FailoverTranscriber(providers, _cooldowns);
    }

    /// <summary>Main cleanup provider (with its fallback model) first, then backups that handle chat.</summary>
    private FailoverPostProcessor MakePostProcessor()
    {
        var timeout = AppSettings.EffectiveTimeout(_settings.PostProcessingTimeoutSeconds);
        var providers = new List<(string, IPostProcessor)>
        {
            ("main provider", new PostProcessingService(
                _apiKey, _settings.ApiBaseUrl, _cooldowns, _settings.PostProcessingModel, _settings.PostProcessingFallbackModel,
                _settings.InstructionExecutionGuardEnabled, timeout)),
        };
        foreach (var (backup, key, label) in ActiveBackups(_settings).Where(b => b.Backup.HandlesChat))
        {
            providers.Add((label, new PostProcessingService(
                key, backup.ChatBaseUrl, _cooldowns, backup.ChatModel, backup.ChatModel,
                _settings.InstructionExecutionGuardEnabled, timeout, transport: null, cooldownScope: ProviderRoster.ChatCooldownScope(backup.ChatBaseUrl))));
        }

        return new FailoverPostProcessor(providers);
    }

    /// <summary>Main context provider first, then backups that handle chat.</summary>
    private List<(string, ContextInferenceService)> MakeContextProviders(AppSettings settings)
    {
        var timeout = AppSettings.EffectiveTimeout(settings.ContextRequestTimeoutSeconds);
        var providers = new List<(string, ContextInferenceService)>
        {
            ("main provider", new ContextInferenceService(_apiKey, settings.ApiBaseUrl, settings.CustomContextPrompt, settings.ContextModel, timeout)),
        };
        foreach (var (backup, key, label) in ActiveBackups(settings).Where(b => b.Backup.HandlesChat))
        {
            providers.Add((label, new ContextInferenceService(key, backup.ChatBaseUrl, settings.CustomContextPrompt, backup.ChatModel, timeout)));
        }

        return providers;
    }

    private void RecordHistory(string raw, string final, string prompt, DictationContext context, string status, SessionIntent intent, string? audioFileName, string debugStatus)
    {
        var item = new PipelineHistoryItem
        {
            Intent = intent.PersistedIntent,
            SelectedText = intent.SelectedText,
            CapturedSelection = context.SelectedText,
            Timestamp = DateTimeOffset.Now,
            RawTranscript = raw,
            PostProcessedTranscript = final,
            PostProcessingPrompt = prompt,
            SystemPrompt = TranscriptProcessor.ResolvedSystemPrompt(_settings.CustomSystemPrompt),
            ContextSummary = context.ContextSummary,
            ContextSystemPrompt = context.ContextSystemPrompt,
            ContextPrompt = context.ContextPrompt,
            ContextScreenshotDataUrl = context.ScreenshotDataUrl,
            ContextScreenshotStatus = context.ScreenshotStatus,
            PostProcessingStatus = status,
            DebugStatus = debugStatus,
            CustomVocabulary = _settings.CustomVocabulary,
            AudioFileName = audioFileName,
            ContextAppName = context.AppName,
            ContextProcessName = context.ProcessName,
            ContextWindowTitle = context.WindowTitle,
        };
        try
        {
            _history.Append(item, MaxPipelineHistoryCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ErrorMessage = "Unable to save run history entry: " + ex.Message;
        }

        HistoryChanged?.Invoke();
    }

    // MARK: Insertion

    private async Task WaitForShortcutReleaseAsync()
    {
        for (var attempt = 0; attempt < 24 && _hotkeys.HasPressedShortcutInputs; attempt++)
        {
            await Task.Delay(25).ConfigureAwait(true);
        }

        await Task.Delay(PasteAfterShortcutReleaseDelay).ConfigureAwait(true);
    }

    /// <summary>
    /// Returns true when keystrokes may be sent now. With original-field insertion, refocuses the
    /// window that was active when recording started and refuses if that is no longer possible.
    /// </summary>
    private bool PrepareTarget(StopSession session)
    {
        if (session.InsertionGeneration != _insertionGeneration) return false;
        if (!session.UseOriginalField) return true;
        if (session.Target is not { } target || !WindowActivation.IsAlive(target.Window))
        {
            FinishStatus("Original field unavailable — use Paste Again");
            return false;
        }

        if (WindowActivation.Foreground == target.Window) return true;
        if (WindowActivation.Activate(target.Window)) return true;
        FinishStatus("Original field changed or unavailable — use Paste Again");
        return false;
    }

    private async Task InsertTranscriptAsync(string transcript, StopSession session, bool pressEnter)
    {
        await WaitForShortcutReleaseAsync().ConfigureAwait(true);
        if (!PrepareTarget(session)) return;
        var pending = WriteTranscriptToClipboard(transcript);
        if (pending is null && !_clipboardWriteSucceeded)
        {
            ShowError("Couldn't access the clipboard — use Paste Again.", "Error");
            return;
        }

        if (!InputInjector.SendPaste())
        {
            // Leave the transcript on the clipboard (no restore) so the user can paste it by hand.
            FinishStatus("Couldn't paste — text is on the clipboard");
            return;
        }

        if (session.UseOriginalField) FinishStatus("Pasted in original field");
        if (pressEnter)
        {
            await Task.Delay(PressEnterAfterPasteDelay).ConfigureAwait(true);
            if (session.InsertionGeneration == _insertionGeneration && (!session.UseOriginalField || WindowActivation.Foreground == session.Target?.Window))
            {
                if (!InputInjector.SendEnter()) FinishStatus("Couldn't press Enter");
            }
            else if (session.UseOriginalField)
            {
                FinishStatus("Original field is not focused — Enter skipped");
            }
        }

        RestoreClipboardLater(pending);
    }

    private async Task PressEnterWhenReleasedAsync(StopSession session)
    {
        await WaitForShortcutReleaseAsync().ConfigureAwait(true);
        if (!PrepareTarget(session)) return;
        InputInjector.SendEnter();
    }

    /// <summary>Paste Again: re-pastes the last transcript at the cursor.</summary>
    public void PasteLastTranscript()
    {
        if (LastTranscript.Length == 0) return;
        var text = LastTranscript;
        _ = PasteAgainAsync(text);
    }

    private async Task PasteAgainAsync(string text)
    {
        await WaitForShortcutReleaseAsync().ConfigureAwait(true);
        var pending = WriteTranscriptToClipboard(text);
        if (pending is null && !_clipboardWriteSucceeded) return;
        if (!InputInjector.SendPaste())
        {
            FinishStatus("Couldn't paste — text is on the clipboard");
            return;
        }

        RestoreClipboardLater(pending);
    }

    private bool _clipboardWriteSucceeded;

    // The most recent scheduled restore; a paste before it fires reuses its original snapshot.
    private PendingClipboardRestore? _pendingRestore;

    private PendingClipboardRestore? WriteTranscriptToClipboard(string transcript)
    {
        var snapshot = !_settings.PreserveClipboard ? null : _pendingRestore?.Snapshot ?? _clipboard.TakeSnapshot();
        // An incomplete snapshot would restore only part of the user's clipboard; keep the dictation instead.
        if (snapshot is { IsComplete: false }) snapshot = null;
        var text = TranscriptCommands.TextForInsertion(transcript);
        _clipboardWriteSucceeded = _clipboard.WriteText(text, excludeFromHistory: !_settings.KeepDictationInClipboardHistory);
        if (!_clipboardWriteSucceeded || snapshot is null) return null;
        return new PendingClipboardRestore(snapshot, _clipboard.SequenceNumber, text);
    }

    private void RestoreClipboardLater(PendingClipboardRestore? pending)
    {
        if (pending is null) return;
        _pendingRestore = pending;
        _ = AfterDelay(ClipboardRestoreDelay, CancellationToken.None, () =>
        {
            if (ReferenceEquals(_pendingRestore, pending)) _pendingRestore = null;
            // Restore when nothing changed, or when the clipboard still holds exactly our text
            // (so a deliberate copy by the user in the meantime is never clobbered).
            if (_clipboard.SequenceNumber == pending.ExpectedSequenceNumber || _clipboard.ReadText() == pending.WrittenText)
            {
                _clipboard.Restore(pending.Snapshot);
            }
        });
    }

    /// <summary>Adds the word(s) currently on the clipboard to the custom vocabulary.</summary>
    public string? AddClipboardToVocabulary()
    {
        var text = _clipboard.ReadText();
        if (string.IsNullOrWhiteSpace(text)) return null;
        var (vocabulary, added) = TranscriptCommands.AddWordsToVocabulary(_settings.CustomVocabulary, text);
        if (added is null) return null;
        _settings.CustomVocabulary = vocabulary;
        _store.SaveSettings(_settings);
        StateChanged?.Invoke();
        return added;
    }

    // MARK: History actions

    public void DeleteHistoryItem(Guid id)
    {
        _history.Delete(id);
        HistoryChanged?.Invoke();
    }

    public void ClearHistory()
    {
        _history.Clear();
        HistoryChanged?.Invoke();
    }

    public async Task RetryAsync(PipelineHistoryItem item)
    {
        if (item.AudioFileName is not { } audioFileName || !_retrying.Add(item.Id)) return;
        HistoryChanged?.Invoke();
        try
        {
            var audio = _history.LoadAudio(audioFileName);
            if (audio is null)
            {
                ErrorMessage = "Audio file not found for retry.";
                StateChanged?.Invoke();
                return;
            }

            var restoredContext = new DictationContext(
                null, null, null, null,
                item.ContextSummary,
                item.ContextSystemPrompt,
                item.ContextPrompt,
                item.ContextScreenshotDataUrl,
                item.ContextScreenshotDataUrl is null ? null : "image/jpeg",
                null);
            PipelineHistoryItem updated;
            try
            {
                var (raw, transcriptionProvider) = await MakeTranscriber().TranscribeAsync(audio, "recording.wav", CancellationToken.None).ConfigureAwait(true);
                var postProcessor = MakePostProcessor();
                var parsed = TranscriptCommands.Parse(raw, _settings.PressEnterVoiceCommandEnabled);
                var intent = SessionIntent.FromPersisted(item.Intent, item.SelectedText);
                var result = await TranscriptProcessor.ProcessAsync(
                    parsed.Transcript, intent, restoredContext, postProcessor, _settings.VoiceMacros, item.CustomVocabulary,
                    _settings.CustomSystemPrompt, _settings.OutputLanguage, _settings.DictationLanguageName, _settings.PreserveExactWording,
                    null, CancellationToken.None).ConfigureAwait(true);
                var final = result.FinalTranscript.Trim();
                updated = item with
                {
                    RawTranscript = parsed.Transcript,
                    PostProcessedTranscript = final,
                    PostProcessingPrompt = result.Prompt,
                    PostProcessingStatus = TranscriptProcessingOutcome.StatusMessage(result.Outcome, parsed, isRetry: true)
                        + (BackupUsageNote(transcriptionProvider.IsBackup ? transcriptionProvider.Label : null, null, postProcessor.LastBackupLabel) is { } retryNote ? "; " + retryNote : ""),
                    DebugStatus = "Retried",
                };
                if (final.Length != 0)
                {
                    LastTranscript = final;
                    _clipboard.WriteText(final, excludeFromHistory: !_settings.KeepDictationInClipboardHistory);
                }
            }
            catch (Exception ex)
            {
                updated = item with { PostProcessingStatus = "Error: " + ex.Message, DebugStatus = "Retry failed" };
            }

            _history.Update(updated);
        }
        finally
        {
            _retrying.Remove(item.Id);
            HistoryChanged?.Invoke();
        }
    }

    // MARK: Helpers

    private void PlaySound(AlertSound sound)
    {
        if (_settings.AlertSoundsEnabled) _sounds.Play(sound, _settings.SoundVolume);
    }

    private void SetStatus(string status)
    {
        _status = status;
        StateChanged?.Invoke();
    }

    private void FinishStatus(string status)
    {
        SetStatus(status);
        ScheduleReadyReset(TimeSpan.FromSeconds(3), status);
    }

    private void ScheduleReadyReset(TimeSpan delay, params string[] matching)
    {
        _ = AfterDelay(delay, CancellationToken.None, () =>
        {
            if (_isRecording || _isTranscribing) return;
            if (matching.Length != 0 && !matching.Contains(_status)) return;
            ErrorMessage = null;
            SetStatus("Ready");
        });
    }

    /// <summary>Runs an action on the UI thread after a delay unless cancelled.</summary>
    private static async Task AfterDelay(TimeSpan delay, CancellationToken token, Action action)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        action();
    }

    /// <summary>Called when the session is locked or the user switches accounts.</summary>
    public void HandleSessionSwitch()
    {
        _hotkeys.ResetState();
        if (_isRecording && _activeMode == RecordingTriggerMode.Toggle) CancelToggleSession();
    }

    public void Dispose()
    {
        _transcriptionCts?.Cancel();
        _contextCts?.Cancel();
        _recorder.Dispose();
        TearDownRealtime();
        _muter.RestoreIfNeeded();
        _hotkeys.Dispose();
        _clipboard.Dispose();
        _sounds.Dispose();
        _overlay.Dispose();
    }
}
