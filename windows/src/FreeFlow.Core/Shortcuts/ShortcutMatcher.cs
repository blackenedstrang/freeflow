namespace FreeFlow.Core.Shortcuts;

public abstract record ShortcutInputEvent
{
    public sealed record ModifierChanged(ushort KeyCode, bool IsDown) : ShortcutInputEvent;
    public sealed record ModifierSnapshot(IReadOnlySet<ushort> PressedModifierKeyCodes) : ShortcutInputEvent;
    public sealed record KeyChanged(ushort KeyCode, bool IsDown, bool IsRepeat) : ShortcutInputEvent;
    public sealed record BackendReset : ShortcutInputEvent;
}

public enum ShortcutConsumeDecision
{
    Consume,
    Passthrough,
}

/// <summary>Pressed-key state for the shortcut reducer. Copied (never shared) between reductions.</summary>
public sealed class ShortcutInputState
{
    public HashSet<ushort> PressedKeyCodes { get; init; } = [];
    public HashSet<ushort> PressedModifierKeyCodes { get; init; } = [];
    public bool HoldIsActive { get; set; }
    public bool ToggleIsActive { get; set; }
    public bool CopyAgainIsActive { get; set; }

    public ShortcutModifiers CurrentModifiers => ShortcutBinding.ModifiersFor(PressedModifierKeyCodes);

    public ShortcutInputState Clone() => new()
    {
        PressedKeyCodes = [.. PressedKeyCodes],
        PressedModifierKeyCodes = [.. PressedModifierKeyCodes],
        HoldIsActive = HoldIsActive,
        ToggleIsActive = ToggleIsActive,
        CopyAgainIsActive = CopyAgainIsActive,
    };

    public bool HasPressedShortcutInputs(ShortcutConfiguration configuration)
    {
        var current = CurrentModifiers;
        foreach (var keyCode in PressedKeyCodes)
        {
            if ((configuration.Hold.Kind == ShortcutBindingKind.Key && configuration.Hold.KeyCode == keyCode)
                || (configuration.Toggle.Kind == ShortcutBindingKind.Key && configuration.Toggle.KeyCode == keyCode)
                || (configuration.CopyAgain.Kind == ShortcutBindingKind.Key && configuration.CopyAgain.KeyCode == keyCode))
            {
                return true;
            }
        }

        return ShortcutMatcher.ReferencesPressedModifiers(configuration.Hold, PressedModifierKeyCodes, current, configuration.PermittedAdditionalExactMatchModifiers)
            || ShortcutMatcher.ReferencesPressedModifiers(configuration.Toggle, PressedModifierKeyCodes, current, configuration.PermittedAdditionalExactMatchModifiers)
            || ShortcutMatcher.ReferencesPressedModifiers(configuration.CopyAgain, PressedModifierKeyCodes, current, configuration.PermittedAdditionalExactMatchModifiers);
    }
}

public sealed record ShortcutMatchResult(ShortcutInputState State, IReadOnlyList<ShortcutEvent> EmittedEvents, ShortcutConsumeDecision ConsumeDecision);

/// <summary>Pure reducer from key events to shortcut events. Port of Sources/ShortcutCore/ShortcutMatcher.swift.</summary>
public static class ShortcutMatcher
{
    public static ShortcutMatchResult Reduce(ShortcutInputState state, ShortcutInputEvent inputEvent, ShortcutConfiguration configuration)
    {
        switch (inputEvent)
        {
            case ShortcutInputEvent.BackendReset:
            {
                var next = state.Clone();
                next.PressedKeyCodes.Clear();
                next.PressedModifierKeyCodes.Clear();
                var events = UpdateActiveBindings(next, configuration);
                return new ShortcutMatchResult(next, events, ShortcutConsumeDecision.Passthrough);
            }

            case ShortcutInputEvent.ModifierSnapshot snapshot:
            {
                var next = state.Clone();
                next.PressedModifierKeyCodes.Clear();
                next.PressedModifierKeyCodes.UnionWith(snapshot.PressedModifierKeyCodes);
                var events = UpdateActiveBindings(next, configuration);
                return new ShortcutMatchResult(next, events, events.Count == 0 ? ShortcutConsumeDecision.Passthrough : ShortcutConsumeDecision.Consume);
            }

            case ShortcutInputEvent.ModifierChanged changed:
            {
                var before = ShouldConsumeModifierEvent(changed.KeyCode, state, configuration);
                var next = state.Clone();
                if (changed.IsDown) next.PressedModifierKeyCodes.Add(changed.KeyCode);
                else next.PressedModifierKeyCodes.Remove(changed.KeyCode);
                var after = ShouldConsumeModifierEvent(changed.KeyCode, next, configuration);
                var events = UpdateActiveBindings(next, configuration);
                return new ShortcutMatchResult(next, events, before || after ? ShortcutConsumeDecision.Consume : ShortcutConsumeDecision.Passthrough);
            }

            case ShortcutInputEvent.KeyChanged key:
            {
                var before = ShouldConsumeKeyEvent(key.KeyCode, state, configuration);
                var next = state.Clone();
                if (key.IsRepeat)
                {
                    return new ShortcutMatchResult(next, [], before ? ShortcutConsumeDecision.Consume : ShortcutConsumeDecision.Passthrough);
                }

                if (key.IsDown) next.PressedKeyCodes.Add(key.KeyCode);
                else next.PressedKeyCodes.Remove(key.KeyCode);
                var after = ShouldConsumeKeyEvent(key.KeyCode, next, configuration);
                var events = UpdateActiveBindings(next, configuration);
                return new ShortcutMatchResult(next, events, before || after ? ShortcutConsumeDecision.Consume : ShortcutConsumeDecision.Passthrough);
            }

            default:
                return new ShortcutMatchResult(state, [], ShortcutConsumeDecision.Passthrough);
        }
    }

    private static List<ShortcutEvent> UpdateActiveBindings(ShortcutInputState state, ShortcutConfiguration configuration)
    {
        var previousHold = state.HoldIsActive;
        var previousToggle = state.ToggleIsActive;
        var previousCopyAgain = state.CopyAgainIsActive;
        state.HoldIsActive = BindingIsActive(configuration.Hold, state, configuration);
        state.ToggleIsActive = BindingIsActive(configuration.Toggle, state, configuration);
        state.CopyAgainIsActive = BindingIsActive(configuration.CopyAgain, state, configuration);

        var activations = new List<(ShortcutEvent Event, int Score)>();
        var deactivations = new List<(ShortcutEvent Event, int Score)>();
        if (!previousHold && state.HoldIsActive) activations.Add((ShortcutEvent.HoldActivated, configuration.Hold.SpecificityScore));
        if (!previousToggle && state.ToggleIsActive) activations.Add((ShortcutEvent.ToggleActivated, configuration.Toggle.SpecificityScore));
        // Paste Again is a one-shot: fire on the leading edge only.
        if (!previousCopyAgain && state.CopyAgainIsActive) activations.Add((ShortcutEvent.CopyAgainTriggered, configuration.CopyAgain.SpecificityScore));
        if (previousHold && !state.HoldIsActive) deactivations.Add((ShortcutEvent.HoldDeactivated, configuration.Hold.SpecificityScore));
        if (previousToggle && !state.ToggleIsActive) deactivations.Add((ShortcutEvent.ToggleDeactivated, configuration.Toggle.SpecificityScore));

        // Stable sorts, matching Swift's sorted(by:) ordering for equal scores in practice.
        return activations.OrderByDescending(a => a.Score).Select(a => a.Event)
            .Concat(deactivations.OrderBy(d => d.Score).Select(d => d.Event))
            .ToList();
    }

    private static bool BindingIsActive(ShortcutBinding binding, ShortcutInputState state, ShortcutConfiguration configuration)
    {
        if (binding.IsDisabled) return false;
        if (!ModifiersAreActive(binding, state.PressedModifierKeyCodes, state.CurrentModifiers, configuration.PermittedAdditionalExactMatchModifiers)) return false;
        return binding.Kind switch
        {
            ShortcutBindingKind.Key => state.PressedKeyCodes.Contains(binding.KeyCode),
            ShortcutBindingKind.ModifierKey => state.PressedModifierKeyCodes.Contains(binding.KeyCode),
            _ => false,
        };
    }

    private static bool ShouldConsumeKeyEvent(ushort keyCode, ShortcutInputState state, ShortcutConfiguration configuration) =>
        new[] { configuration.Hold, configuration.Toggle, configuration.CopyAgain }
            .Where(b => b.Kind == ShortcutBindingKind.Key && b.KeyCode == keyCode)
            .Any(b => BindingIsActive(b, state, configuration));

    private static bool ShouldConsumeModifierEvent(ushort keyCode, ShortcutInputState state, ShortcutConfiguration configuration) =>
        new[] { configuration.Hold, configuration.Toggle, configuration.CopyAgain }
            .Where(b => b.Kind is ShortcutBindingKind.Key or ShortcutBindingKind.ModifierKey && ModifierEventAffects(keyCode, b))
            .Any(b => BindingIsActive(b, state, configuration));

    private static bool ModifierEventAffects(ushort keyCode, ShortcutBinding binding)
    {
        if (binding.KeyCode == keyCode) return true;
        if (binding.ExactModifierKeyCodes is not null) return ShortcutBinding.ModifierKeyCodes.Contains(keyCode);
        return ShortcutBinding.ModifierKeyCodes.Contains(keyCode)
            && ShortcutBinding.LogicalModifier(keyCode) is { } modifier
            && binding.Modifiers.HasFlag(modifier);
    }

    private static bool ModifiersAreActive(ShortcutBinding binding, IReadOnlySet<ushort> pressed, ShortcutModifiers current, ShortcutModifiers permittedAdditional)
    {
        if ((current & binding.Modifiers) != binding.Modifiers) return false;
        if (binding.ExactModifierKeyCodes is not { } exact) return true;
        return ShortcutBinding.ExactModifierKeyCodesMatch(pressed, exact, permittedAdditional);
    }

    internal static bool ReferencesPressedModifiers(ShortcutBinding binding, IReadOnlySet<ushort> pressed, ShortcutModifiers current, ShortcutModifiers permittedAdditional)
    {
        if (binding.ExactModifierKeyCodes is { } exact)
        {
            if (exact.Any(pressed.Contains)) return true;
            if (permittedAdditional != ShortcutModifiers.None
                && ShortcutBinding.MatchingModifierKeyCodes(permittedAdditional).Any(pressed.Contains))
            {
                return true;
            }
        }
        else if ((binding.Modifiers & current) != ShortcutModifiers.None)
        {
            return true;
        }

        return binding.Kind == ShortcutBindingKind.ModifierKey && pressed.Contains(binding.KeyCode);
    }
}
