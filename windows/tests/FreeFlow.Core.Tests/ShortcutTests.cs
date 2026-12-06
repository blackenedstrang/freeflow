using FreeFlow.Core.Shortcuts;
using static FreeFlow.Core.Shortcuts.ShortcutInputEvent;

namespace FreeFlow.Core.Tests;

internal static class ShortcutTests
{
    private const ushort F5 = 0x74;
    private const ushort Grave = 0xC0;

    private static ShortcutBinding Key(ushort vk, ShortcutModifiers modifiers = ShortcutModifiers.None, IReadOnlyCollection<ushort>? exact = null) =>
        new(vk, "K", modifiers, ShortcutBindingKind.Key, null, exact);

    private static ShortcutConfiguration Config(ShortcutBinding hold, ShortcutBinding? toggle = null, ShortcutBinding? copyAgain = null, ShortcutModifiers permitted = ShortcutModifiers.None) =>
        new(hold, toggle ?? ShortcutBinding.Disabled, copyAgain ?? ShortcutBinding.Disabled, permitted);

    private static ShortcutMatchResult Run(ShortcutConfiguration config, params ShortcutInputEvent[] events)
    {
        var state = new ShortcutInputState();
        ShortcutMatchResult? result = null;
        foreach (var e in events)
        {
            result = ShortcutMatcher.Reduce(state, e, config);
            state = result.State;
        }

        return result!;
    }

    public static void TestRightCtrlHoldLifecycle()
    {
        var config = Config(ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle);
        var down = Run(config, new ModifierChanged(VirtualKeys.RControl, true));
        T.SequenceEqual(down.EmittedEvents, [ShortcutEvent.HoldActivated]);
        // Same as macOS; HotkeyManager never swallows modifier keys regardless of this decision.
        T.Equal(down.ConsumeDecision, ShortcutConsumeDecision.Consume);
        var up = ShortcutMatcher.Reduce(down.State, new ModifierChanged(VirtualKeys.RControl, false), config);
        T.SequenceEqual(up.EmittedEvents, [ShortcutEvent.HoldDeactivated]);
    }

    public static void TestLeftCtrlDoesNotTriggerRightCtrlPreset()
    {
        var config = Config(ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle);
        T.SequenceEqual(Run(config, new ModifierChanged(VirtualKeys.LControl, true)).EmittedEvents, []);
    }

    public static void TestToggleIsRightCtrlPlusShift()
    {
        // Port of testDefaultShortcutSpecificityOrdering: the more specific toggle is emitted first,
        // and the session controller then ignores the hold activation.
        var config = Config(ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle);
        var shift = ShortcutMatcher.Reduce(new ShortcutInputState(), new ModifierChanged(VirtualKeys.LShift, true), config);
        var ctrl = ShortcutMatcher.Reduce(shift.State, new ModifierChanged(VirtualKeys.RControl, true), config);
        var up = ShortcutMatcher.Reduce(ctrl.State, new ModifierChanged(VirtualKeys.RControl, false), config);
        T.SequenceEqual(ctrl.EmittedEvents, [ShortcutEvent.ToggleActivated, ShortcutEvent.HoldActivated]);
        T.SequenceEqual(up.EmittedEvents, [ShortcutEvent.HoldDeactivated, ShortcutEvent.ToggleDeactivated]);
        var session = new DictationShortcutSessionController();
        var actions = ctrl.EmittedEvents.Select(e => session.Handle(e, false, false, TimeSpan.Zero)).ToList();
        T.SequenceEqual(actions, [new DictationShortcutAction.Start(RecordingTriggerMode.Toggle), null]);
    }

    public static void TestExactModifierMatching()
    {
        HashSet<ushort> exactCtrl = [VirtualKeys.LControl, VirtualKeys.RControl];
        T.Expect(ShortcutBinding.ExactModifierKeyCodesMatch(new HashSet<ushort> { VirtualKeys.RControl }, exactCtrl), "Generic Ctrl accepts Right Ctrl");
        T.Expect(ShortcutBinding.ExactModifierKeyCodesMatch(new HashSet<ushort> { VirtualKeys.LControl }, exactCtrl), "Generic Ctrl accepts Left Ctrl");
        T.Expect(!ShortcutBinding.ExactModifierKeyCodesMatch(new HashSet<ushort> { VirtualKeys.LControl, VirtualKeys.LShift }, [VirtualKeys.LControl]), "Unexpected Shift invalidates");
        T.Expect(ShortcutBinding.ExactModifierKeyCodesMatch(new HashSet<ushort> { VirtualKeys.LControl, VirtualKeys.LShift }, [VirtualKeys.LControl], ShortcutModifiers.Shift), "Permitted Shift is allowed");
    }

    public static void TestReducerHonorsExactModifierMatching()
    {
        var binding = Key(F5, ShortcutModifiers.Control, [VirtualKeys.LControl]);
        var config = Config(binding);
        T.SequenceEqual(Run(config, new ModifierChanged(VirtualKeys.RControl, true), new KeyChanged(F5, true, false)).EmittedEvents, []);
        T.SequenceEqual(Run(config, new ModifierChanged(VirtualKeys.LControl, true), new KeyChanged(F5, true, false)).EmittedEvents, [ShortcutEvent.HoldActivated]);
        T.SequenceEqual(Run(config, new ModifierChanged(VirtualKeys.LControl, true), new ModifierChanged(VirtualKeys.LShift, true), new KeyChanged(F5, true, false)).EmittedEvents, []);
        var permitted = Config(binding, permitted: ShortcutModifiers.Shift);
        T.SequenceEqual(Run(permitted, new ModifierChanged(VirtualKeys.LControl, true), new ModifierChanged(VirtualKeys.LShift, true), new KeyChanged(F5, true, false)).EmittedEvents, [ShortcutEvent.HoldActivated]);
    }

    public static void TestRepeatedKeyDownDoesNotReactivate()
    {
        var config = Config(Key(F5));
        var first = ShortcutMatcher.Reduce(new ShortcutInputState(), new KeyChanged(F5, true, false), config);
        var repeated = ShortcutMatcher.Reduce(first.State, new KeyChanged(F5, true, true), config);
        T.SequenceEqual(first.EmittedEvents, [ShortcutEvent.HoldActivated]);
        T.SequenceEqual(repeated.EmittedEvents, []);
        T.Equal(repeated.ConsumeDecision, ShortcutConsumeDecision.Consume);
    }

    public static void TestPasteAgainFiresOnLeadingEdgeOnly()
    {
        var config = Config(ShortcutBinding.Disabled, copyAgain: Key(F5));
        var down = ShortcutMatcher.Reduce(new ShortcutInputState(), new KeyChanged(F5, true, false), config);
        var repeat = ShortcutMatcher.Reduce(down.State, new KeyChanged(F5, true, true), config);
        var up = ShortcutMatcher.Reduce(repeat.State, new KeyChanged(F5, false, false), config);
        var again = ShortcutMatcher.Reduce(up.State, new KeyChanged(F5, true, false), config);
        T.SequenceEqual(down.EmittedEvents, [ShortcutEvent.CopyAgainTriggered]);
        T.SequenceEqual(repeat.EmittedEvents, []);
        T.SequenceEqual(up.EmittedEvents, []);
        T.SequenceEqual(again.EmittedEvents, [ShortcutEvent.CopyAgainTriggered]);
    }

    public static void TestBackendResetClearsActiveBindings()
    {
        var config = Config(ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle);
        var shiftDown = Run(config, new ModifierChanged(VirtualKeys.LShift, true), new ModifierChanged(VirtualKeys.RControl, true));
        var reset = ShortcutMatcher.Reduce(shiftDown.State, new BackendReset(), config);
        T.Expect(reset.EmittedEvents.Contains(ShortcutEvent.ToggleDeactivated), "Reset must deactivate the active toggle");
        T.Expect(reset.State.PressedKeyCodes.Count == 0 && reset.State.PressedModifierKeyCodes.Count == 0, "Reset clears pressed keys");
        T.Expect(!reset.State.HoldIsActive && !reset.State.ToggleIsActive, "Reset clears active bindings");
    }

    public static void TestModifierSnapshotDoesNotLeaveStuckShortcut()
    {
        var config = Config(ShortcutBinding.DefaultHold);
        var down = Run(config, new ModifierChanged(VirtualKeys.RControl, true));
        var snapshot = ShortcutMatcher.Reduce(down.State, new ModifierSnapshot(new HashSet<ushort>()), config);
        T.SequenceEqual(snapshot.EmittedEvents, [ShortcutEvent.HoldDeactivated]);
    }

    public static void TestConflictDetection()
    {
        T.Expect(ShortcutBinding.DefaultHold.ConflictsWith(ShortcutBinding.DefaultHold), "Identical bindings conflict");
        T.Expect(!ShortcutBinding.DefaultHold.ConflictsWith(ShortcutBinding.DefaultToggle), "Right Ctrl and Right Ctrl + Shift are distinct");
        T.Expect(!ShortcutBinding.Disabled.ConflictsWith(ShortcutBinding.Disabled), "Disabled never conflicts");
        T.Equal(ShortcutRules.ValidateAssignment(ShortcutBinding.DefaultHold, ShortcutRole.Toggle, ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle, ShortcutBinding.Disabled, false, CommandModeManualModifier.Alt),
            "Hold and tap shortcuts must be distinct.");
        T.Equal(ShortcutRules.ValidateAssignment(Key(F5), ShortcutRole.CopyAgain, ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle, ShortcutBinding.Disabled, false, CommandModeManualModifier.Alt), null);
        T.Equal(ShortcutRules.ManualModifierCollisionMessage(CommandModeManualModifier.Shift, ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle, ShortcutBinding.Disabled),
            "That modifier is already part of the tap shortcut.");
        T.Equal(ShortcutRules.ManualModifierCollisionMessage(CommandModeManualModifier.Alt, ShortcutBinding.DefaultHold, ShortcutBinding.DefaultToggle, ShortcutBinding.Disabled), null);
    }

    public static void TestBindingJsonRoundTrip()
    {
        var binding = Key(F5, ShortcutModifiers.Control | ShortcutModifiers.Alt, [VirtualKeys.LControl, VirtualKeys.RMenu]);
        var json = System.Text.Json.JsonSerializer.Serialize(binding, Settings.SettingsStore.JsonOptions);
        var back = System.Text.Json.JsonSerializer.Deserialize<ShortcutBinding>(json, Settings.SettingsStore.JsonOptions);
        T.Equal(back, binding);
        T.Equal(back!.Id, binding.Id);
    }

    public static void TestCaptureBuildsBindings()
    {
        var bare = ShortcutCapture.FromModifierKeyCode(VirtualKeys.RMenu, new HashSet<ushort> { VirtualKeys.RMenu }, allowBareModifier: true);
        T.Equal(bare?.Kind, ShortcutBindingKind.ModifierKey);
        T.Equal(bare?.KeyCode, VirtualKeys.RMenu);
        T.Equal(ShortcutCapture.FromModifierKeyCode(VirtualKeys.RMenu, new HashSet<ushort> { VirtualKeys.RMenu }), null);
        var key = ShortcutCapture.FromKey(F5, "F5", new HashSet<ushort> { VirtualKeys.LControl });
        T.Equal(key?.Modifiers, ShortcutModifiers.Control);
        T.Equal(ShortcutCapture.FromKey(VirtualKeys.LShift, "Shift", new HashSet<ushort>()), null);
    }

    // ---- Session controller ----

    private static DictationShortcutAction? Tap(DictationShortcutSessionController c, ShortcutEvent e, double at) =>
        c.Handle(e, isTranscribing: false, doubleTapToToggleEnabled: true, TimeSpan.FromSeconds(at));

    public static void TestHoldSessionControllerLifecycle()
    {
        var c = new DictationShortcutSessionController();
        T.Equal(c.Handle(ShortcutEvent.HoldActivated, true, false, TimeSpan.Zero), null);
        T.Equal(c.Handle(ShortcutEvent.HoldActivated, false, false, TimeSpan.Zero), new DictationShortcutAction.Start(RecordingTriggerMode.Hold));
        T.Equal(c.Handle(ShortcutEvent.HoldDeactivated, false, false, TimeSpan.Zero), new DictationShortcutAction.Stop());
        T.Equal(c.ActiveMode, null);
    }

    public static void TestToggleSessionControllerLifecycle()
    {
        var c = new DictationShortcutSessionController();
        T.Equal(c.Handle(ShortcutEvent.ToggleActivated, false, false, TimeSpan.Zero), new DictationShortcutAction.Start(RecordingTriggerMode.Toggle));
        T.Equal(c.Handle(ShortcutEvent.ToggleActivated, false, false, TimeSpan.Zero), null);
        T.Equal(c.Handle(ShortcutEvent.ToggleDeactivated, false, false, TimeSpan.Zero), null);
        T.Equal(c.ToggleStopArmed, true);
        T.Equal(c.Handle(ShortcutEvent.ToggleActivated, false, false, TimeSpan.Zero), new DictationShortcutAction.Stop());
        T.Equal(c.ActiveMode, null);
    }

    public static void TestHoldToToggleSessionControllerLifecycle()
    {
        var c = new DictationShortcutSessionController();
        T.Equal(c.Handle(ShortcutEvent.HoldActivated, false, false, TimeSpan.Zero), new DictationShortcutAction.Start(RecordingTriggerMode.Hold));
        T.Equal(c.Handle(ShortcutEvent.ToggleActivated, false, false, TimeSpan.Zero), new DictationShortcutAction.SwitchedToToggle());
        T.Equal(c.Handle(ShortcutEvent.HoldDeactivated, false, false, TimeSpan.Zero), null);
        T.Equal(c.ActiveMode, RecordingTriggerMode.Toggle);
        T.Equal(c.Handle(ShortcutEvent.CopyAgainTriggered, false, false, TimeSpan.Zero), null);
    }

    public static void TestDoubleTapIsOffByDefault()
    {
        var c = new DictationShortcutSessionController();
        T.Equal(c.Handle(ShortcutEvent.HoldActivated, false, false, TimeSpan.Zero), new DictationShortcutAction.Start(RecordingTriggerMode.Hold));
        T.Equal(c.Handle(ShortcutEvent.HoldDeactivated, false, false, TimeSpan.FromSeconds(0.1)), new DictationShortcutAction.Stop());
    }

    public static void TestDoubleTapLatchesAndHoldShortcutStops()
    {
        var c = new DictationShortcutSessionController();
        T.Equal(Tap(c, ShortcutEvent.HoldActivated, 0), new DictationShortcutAction.Start(RecordingTriggerMode.Hold));
        T.Equal(Tap(c, ShortcutEvent.HoldDeactivated, 0.1), new DictationShortcutAction.AwaitDoubleTap(DictationShortcutSessionController.DoubleTapWindow));
        T.Equal(Tap(c, ShortcutEvent.HoldActivated, 0.2), new DictationShortcutAction.SwitchedToToggle());
        T.Equal(c.HandleDoubleTapTimeout(), null);
        T.Equal(Tap(c, ShortcutEvent.HoldDeactivated, 0.3), null);
        T.Equal(Tap(c, ShortcutEvent.HoldActivated, 5), new DictationShortcutAction.Stop());
        T.Equal(c.ActiveMode, null);
    }

    public static void TestSingleTapStopsWhenDoubleTapWindowExpires()
    {
        var c = new DictationShortcutSessionController();
        Tap(c, ShortcutEvent.HoldActivated, 0);
        Tap(c, ShortcutEvent.HoldDeactivated, 0.1);
        T.Equal(c.HandleDoubleTapTimeout(), new DictationShortcutAction.Stop());
        T.Equal(c.HandleDoubleTapTimeout(), null);
    }

    public static void TestLongHoldStopsImmediatelyWithDoubleTapEnabled()
    {
        var c = new DictationShortcutSessionController();
        Tap(c, ShortcutEvent.HoldActivated, 0);
        T.Equal(Tap(c, ShortcutEvent.HoldDeactivated, 1), new DictationShortcutAction.Stop());
    }

    public static void TestDoubleTapModifierChordThroughMatcher()
    {
        var config = Config(Key(Grave, ShortcutModifiers.Alt));
        var c = new DictationShortcutSessionController();
        var state = new ShortcutInputState();
        var actions = new List<DictationShortcutAction>();
        var now = 0.0;
        ShortcutInputEvent[] inputs =
        [
            new ModifierChanged(VirtualKeys.LMenu, true),
            new KeyChanged(Grave, true, false), new KeyChanged(Grave, false, false),
            new KeyChanged(Grave, true, false), new KeyChanged(Grave, false, false),
            new ModifierChanged(VirtualKeys.LMenu, false),
        ];
        foreach (var input in inputs)
        {
            var r = ShortcutMatcher.Reduce(state, input, config);
            state = r.State;
            foreach (var e in r.EmittedEvents)
            {
                if (Tap(c, e, now) is { } a) actions.Add(a);
            }

            now += 0.1;
        }

        T.SequenceEqual(actions, [
            new DictationShortcutAction.Start(RecordingTriggerMode.Hold),
            new DictationShortcutAction.AwaitDoubleTap(DictationShortcutSessionController.DoubleTapWindow),
            new DictationShortcutAction.SwitchedToToggle(),
        ]);
    }

    public static void TestCleanupPreferenceLatches()
    {
        var session = new ShortcutCleanupSession();
        T.Equal(session.Start(ShortcutCleanupSessionOrigin.HoldShortcut, false, ShortcutCleanupPreference.PreserveExactWording, ShortcutCleanupPreference.Inherit), true);
        T.Equal(session.Start(ShortcutCleanupSessionOrigin.ToggleShortcut, true, ShortcutCleanupPreference.Inherit, ShortcutCleanupPreference.Cleanup), false);
        T.Equal(session.Start(ShortcutCleanupSessionOrigin.Menu, true, ShortcutCleanupPreference.Cleanup, ShortcutCleanupPreference.Cleanup), true);
        session.Reset();
        T.Equal(session.PreserveExactWording, null);
    }
}
