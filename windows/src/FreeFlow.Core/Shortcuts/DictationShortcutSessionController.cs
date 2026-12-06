namespace FreeFlow.Core.Shortcuts;

public abstract record DictationShortcutAction
{
    public sealed record Start(RecordingTriggerMode Mode) : DictationShortcutAction;
    public sealed record Stop : DictationShortcutAction;
    public sealed record SwitchedToToggle : DictationShortcutAction;

    /// <summary>A short hold press ended; wait this long for a second press, then call HandleDoubleTapTimeout.</summary>
    public sealed record AwaitDoubleTap(TimeSpan Window) : DictationShortcutAction;
}

/// <summary>Hold/toggle/double-tap session state machine. Port of DictationShortcutSessionController.swift.</summary>
public sealed class DictationShortcutSessionController
{
    public static readonly TimeSpan DoubleTapMaxPressDuration = TimeSpan.FromSeconds(0.3);
    public static readonly TimeSpan DoubleTapWindow = TimeSpan.FromSeconds(0.3);

    private TimeSpan? _holdStartedAt;
    private bool _awaitingDoubleTap;
    private bool _latchedByDoubleTap;
    private bool _holdStopArmed;

    public RecordingTriggerMode? ActiveMode { get; private set; }
    public bool ToggleStopArmed { get; private set; }

    public DictationShortcutAction? Handle(ShortcutEvent shortcutEvent, bool isTranscribing, bool doubleTapToToggleEnabled, TimeSpan now)
    {
        if (shortcutEvent == ShortcutEvent.CopyAgainTriggered) return null;

        if (ActiveMode is null)
        {
            if (isTranscribing) return null;
            switch (shortcutEvent)
            {
                case ShortcutEvent.ToggleActivated:
                    ActiveMode = RecordingTriggerMode.Toggle;
                    ToggleStopArmed = false;
                    return new DictationShortcutAction.Start(RecordingTriggerMode.Toggle);
                case ShortcutEvent.HoldActivated:
                    ActiveMode = RecordingTriggerMode.Hold;
                    ToggleStopArmed = false;
                    _holdStartedAt = now;
                    return new DictationShortcutAction.Start(RecordingTriggerMode.Hold);
                default:
                    return null;
            }
        }

        if (ActiveMode == RecordingTriggerMode.Hold)
        {
            switch (shortcutEvent)
            {
                case ShortcutEvent.ToggleActivated:
                    ForceToggleMode();
                    return new DictationShortcutAction.SwitchedToToggle();
                case ShortcutEvent.HoldDeactivated:
                    if (doubleTapToToggleEnabled && _holdStartedAt is { } started && now - started <= DoubleTapMaxPressDuration)
                    {
                        _awaitingDoubleTap = true;
                        return new DictationShortcutAction.AwaitDoubleTap(DoubleTapWindow);
                    }

                    Reset();
                    return new DictationShortcutAction.Stop();
                case ShortcutEvent.HoldActivated:
                    if (!_awaitingDoubleTap) return null;
                    ForceToggleMode();
                    _latchedByDoubleTap = true;
                    // The toggle shortcut was never pressed in this session, so its first press must stop.
                    ToggleStopArmed = true;
                    return new DictationShortcutAction.SwitchedToToggle();
                default:
                    return null;
            }
        }

        switch (shortcutEvent)
        {
            case ShortcutEvent.ToggleDeactivated:
                ToggleStopArmed = true;
                return null;
            case ShortcutEvent.ToggleActivated:
                if (!ToggleStopArmed) return null;
                Reset();
                return new DictationShortcutAction.Stop();
            case ShortcutEvent.HoldDeactivated:
                _holdStopArmed = _latchedByDoubleTap;
                return null;
            case ShortcutEvent.HoldActivated:
                if (!_holdStopArmed) return null;
                Reset();
                return new DictationShortcutAction.Stop();
            default:
                return null;
        }
    }

    public DictationShortcutAction? HandleDoubleTapTimeout()
    {
        if (!_awaitingDoubleTap) return null;
        Reset();
        return new DictationShortcutAction.Stop();
    }

    public void BeginManual(RecordingTriggerMode mode)
    {
        Reset();
        ActiveMode = mode;
    }

    public void ForceToggleMode()
    {
        Reset();
        ActiveMode = RecordingTriggerMode.Toggle;
    }

    public void Reset()
    {
        ActiveMode = null;
        ToggleStopArmed = false;
        _holdStartedAt = null;
        _awaitingDoubleTap = false;
        _latchedByDoubleTap = false;
        _holdStopArmed = false;
    }
}
