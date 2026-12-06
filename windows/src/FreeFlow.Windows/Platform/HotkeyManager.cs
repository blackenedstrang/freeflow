using FreeFlow.Core.Shortcuts;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

/// <summary>
/// Feeds low-level keyboard events into the pure ShortcutMatcher and raises shortcut events on
/// the UI thread. Port of Sources/HotkeyManager.swift + GlobalShortcutBackend.swift.
///
/// Windows-specific policies:
/// - Modifier key events are never swallowed (swallowing one half of a press leaves Windows with a
///   stuck modifier); only non-modifier shortcut keys are consumed, as the matcher decides.
/// - When a shortcut activates while Alt or Win is held, a no-op "mask" key is injected so releasing
///   Alt/Win does not open the window menu or the Start menu.
/// - Modifier state is re-synchronized with GetAsyncKeyState so a missed key-up (lock screen, UAC)
///   cannot leave a shortcut stuck "pressed".
/// </summary>
internal sealed class HotkeyManager : IDisposable
{
    private const ushort MaskKey = 0xE8; // Unassigned virtual key, the conventional menu-mask key.

    private readonly SynchronizationContext _ui;
    private readonly KeyboardHook _hook;
    private readonly Lock _lock = new();
    private readonly System.Threading.Timer _resyncTimer;
    private ShortcutInputState _state = new();
    private ShortcutConfiguration _configuration = ShortcutConfiguration.Disabled;
    private bool _monitoring;
    private Action<RawKeyEvent>? _captureHandler;
    private bool _hookRunning;
    private bool _escapeSwallowed;

    public HotkeyManager(SynchronizationContext ui)
    {
        _ui = ui;
        _hook = new KeyboardHook(HandleRawEvent);
        _resyncTimer = new System.Threading.Timer(_ => ResyncModifiers(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public event Action<ShortcutEvent>? ShortcutTriggered;
    public event Action? EscapePressed;

    /// <summary>Called on the hook thread; must be thread-safe and fast.</summary>
    public Func<bool>? EscapeShouldBeHandled { get; set; }

    public ShortcutModifiers CurrentPressedModifiers
    {
        get { lock (_lock) return _state.CurrentModifiers; }
    }

    public bool HasPressedShortcutInputs
    {
        get { lock (_lock) return _state.HasPressedShortcutInputs(_configuration); }
    }

    public void Start(ShortcutConfiguration configuration)
    {
        lock (_lock)
        {
            _configuration = configuration;
            _state = SnapshotState();
            _monitoring = true;
        }

        EnsureHook();
        _resyncTimer.Change(250, 250);
    }

    public void Stop()
    {
        List<ShortcutEvent> events;
        lock (_lock)
        {
            _monitoring = false;
            events = ResetLocked();
        }

        Dispatch(events);
        _resyncTimer.Change(Timeout.Infinite, Timeout.Infinite);
        StopHookIfIdle();
    }

    /// <summary>Routes raw key events to a capture UI instead of the matcher (used to record a new shortcut).</summary>
    public void BeginCapture(Action<RawKeyEvent> handler)
    {
        List<ShortcutEvent> events;
        lock (_lock)
        {
            _captureHandler = handler;
            events = ResetLocked();
        }

        Dispatch(events);
        EnsureHook();
    }

    public void EndCapture()
    {
        lock (_lock)
        {
            _captureHandler = null;
            _state = SnapshotState();
        }

        StopHookIfIdle();
    }

    /// <summary>Clears pressed-key state, e.g. after the session was locked.</summary>
    public void ResetState()
    {
        List<ShortcutEvent> events;
        lock (_lock) events = ResetLocked();
        Dispatch(events);
    }

    public void Dispose()
    {
        _resyncTimer.Dispose();
        _hook.Dispose();
    }

    private void EnsureHook()
    {
        if (_hookRunning) return;
        _hook.Start();
        _hookRunning = true;
    }

    private void StopHookIfIdle()
    {
        bool idle;
        lock (_lock) idle = !_monitoring && _captureHandler is null;
        if (!idle || !_hookRunning) return;
        _hook.Stop();
        _hookRunning = false;
    }

    private List<ShortcutEvent> ResetLocked()
    {
        var result = ShortcutMatcher.Reduce(_state, new ShortcutInputEvent.BackendReset(), _configuration);
        _state = result.State;
        return result.EmittedEvents.ToList();
    }

    /// <summary>
    /// Starts from the modifiers physically held right now. Bindings already satisfied are marked
    /// active without emitting events, so a key held while settings change cannot start a recording.
    /// </summary>
    private ShortcutInputState SnapshotState() =>
        ShortcutMatcher.Reduce(new ShortcutInputState(), new ShortcutInputEvent.ModifierSnapshot(PhysicallyPressedModifiers()), _configuration).State;

    private static HashSet<ushort> PhysicallyPressedModifiers()
    {
        var pressed = new HashSet<ushort>();
        foreach (var vk in ShortcutBinding.ModifierKeyCodes)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) pressed.Add(vk);
        }

        return pressed;
    }

    private bool HandleRawEvent(RawKeyEvent e)
    {
        Action<RawKeyEvent>? capture;
        lock (_lock) capture = _captureHandler;
        if (capture is not null)
        {
            _ui.Post(_ => capture(e), null);
            // Swallow non-modifier keys while capturing so e.g. F5 does not refresh the page behind the dialog.
            return !ShortcutBinding.ModifierKeyCodes.Contains(e.VirtualKey);
        }

        var isModifier = ShortcutBinding.ModifierKeyCodes.Contains(e.VirtualKey);
        ShortcutMatchResult result;
        lock (_lock)
        {
            if (!_monitoring) return false;
            if (isModifier && e.IsRepeat) return false;
            ShortcutInputEvent input = isModifier
                ? new ShortcutInputEvent.ModifierChanged(e.VirtualKey, e.IsDown)
                : new ShortcutInputEvent.KeyChanged(e.VirtualKey, e.IsDown, e.IsRepeat);
            result = ShortcutMatcher.Reduce(_state, input, _configuration);
            _state = result.State;
        }

        if (result.EmittedEvents.Count != 0)
        {
            if (result.EmittedEvents.Any(ev => ev is ShortcutEvent.HoldActivated or ShortcutEvent.ToggleActivated or ShortcutEvent.CopyAgainTriggered)
                && (result.State.CurrentModifiers & (ShortcutModifiers.Alt | ShortcutModifiers.Win)) != 0)
            {
                ThreadPool.QueueUserWorkItem(_ => InputInjector.SendMaskKey(MaskKey));
            }

            Dispatch(result.EmittedEvents);
        }

        if (!isModifier && result.ConsumeDecision == ShortcutConsumeDecision.Consume) return true;

        if (e.VirtualKey == VirtualKeys.Escape && !e.IsRepeat)
        {
            if (e.IsDown)
            {
                var handle = EscapeShouldBeHandled?.Invoke() ?? false;
                _escapeSwallowed = handle;
                if (handle)
                {
                    _ui.Post(_ => EscapePressed?.Invoke(), null);
                    return true;
                }
            }
            else if (_escapeSwallowed)
            {
                _escapeSwallowed = false;
                return true;
            }
        }

        return false;
    }

    private void ResyncModifiers()
    {
        List<ShortcutEvent> events = [];
        lock (_lock)
        {
            if (!_monitoring || _state.PressedModifierKeyCodes.Count == 0) return;
            foreach (var vk in _state.PressedModifierKeyCodes.ToList())
            {
                if ((GetAsyncKeyState(vk) & 0x8000) != 0) continue;
                var result = ShortcutMatcher.Reduce(_state, new ShortcutInputEvent.ModifierChanged(vk, false), _configuration);
                _state = result.State;
                events.AddRange(result.EmittedEvents);
            }
        }

        Dispatch(events);
    }

    private void Dispatch(IReadOnlyList<ShortcutEvent> events)
    {
        if (events.Count == 0) return;
        var copy = events.ToArray();
        _ui.Post(_ =>
        {
            foreach (var ev in copy) ShortcutTriggered?.Invoke(ev);
        }, null);
    }
}
