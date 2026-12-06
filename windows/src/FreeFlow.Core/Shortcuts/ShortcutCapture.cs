namespace FreeFlow.Core.Shortcuts;

/// <summary>Builds custom bindings from captured key presses. Port of ShortcutBinding.from(event:) helpers.</summary>
public static class ShortcutCapture
{
    public static ShortcutBinding? FromKey(ushort keyCode, string label, IReadOnlySet<ushort> pressedModifierKeyCodes)
    {
        if (ShortcutBinding.ModifierKeyCodes.Contains(keyCode) || label.Trim().Length == 0) return null;
        return new ShortcutBinding(
            keyCode,
            label.Trim(),
            ShortcutBinding.ModifiersFor(pressedModifierKeyCodes),
            ShortcutBindingKind.Key,
            null,
            ShortcutBinding.NormalizedExactModifierKeyCodes(pressedModifierKeyCodes));
    }

    public static ShortcutBinding? FromModifierKeyCode(ushort keyCode, IReadOnlySet<ushort> pressedModifierKeyCodes, bool allowBareModifier = false)
    {
        if (!ShortcutBinding.ModifierKeyCodes.Contains(keyCode) || ShortcutBinding.LogicalModifier(keyCode) is not { } primary) return null;
        var active = ShortcutBinding.ModifiersFor(pressedModifierKeyCodes);
        if (!active.HasFlag(primary)) return null;
        var extra = active & ~primary;
        if (!allowBareModifier && extra == ShortcutModifiers.None) return null;
        return new ShortcutBinding(
            keyCode,
            ShortcutBinding.ExactModifierDisplayLabel(keyCode) ?? "Modifier",
            extra,
            ShortcutBindingKind.ModifierKey,
            null,
            ShortcutBinding.NormalizedExactModifierKeyCodes(pressedModifierKeyCodes));
    }
}
