namespace FreeFlow.Core.Shortcuts;

public enum ShortcutCleanupPreference
{
    Inherit,
    PreserveExactWording,
    Cleanup,
}

public enum ShortcutCleanupSessionOrigin
{
    Menu,
    HoldShortcut,
    ToggleShortcut,
}

/// <summary>Latches the per-shortcut "preserve exact wording" choice at recording start.</summary>
public sealed class ShortcutCleanupSession
{
    public bool? PreserveExactWording { get; private set; }

    public bool Start(ShortcutCleanupSessionOrigin origin, bool globalPreserveExactWording, ShortcutCleanupPreference holdPreference, ShortcutCleanupPreference togglePreference)
    {
        ShortcutCleanupPreference? preference = origin switch
        {
            ShortcutCleanupSessionOrigin.HoldShortcut => holdPreference,
            ShortcutCleanupSessionOrigin.ToggleShortcut => togglePreference,
            _ => null,
        };
        var effective = preference switch
        {
            ShortcutCleanupPreference.PreserveExactWording => true,
            ShortcutCleanupPreference.Cleanup => false,
            _ => globalPreserveExactWording,
        };
        PreserveExactWording = effective;
        return effective;
    }

    public void Reset() => PreserveExactWording = null;

    public static ShortcutCleanupSessionOrigin OriginFor(RecordingTriggerMode mode) =>
        mode == RecordingTriggerMode.Hold ? ShortcutCleanupSessionOrigin.HoldShortcut : ShortcutCleanupSessionOrigin.ToggleShortcut;
}

/// <summary>Validation rules for assigning shortcuts. Port of AppState.setShortcut / collision checks.</summary>
public static class ShortcutRules
{
    public static string? ValidateAssignment(
        ShortcutBinding binding,
        ShortcutRole role,
        ShortcutBinding hold,
        ShortcutBinding toggle,
        ShortcutBinding copyAgain,
        bool commandModeManualActive,
        CommandModeManualModifier manualModifier)
    {
        binding = binding.NormalizedForStorageMigration();
        if (role is ShortcutRole.Hold or ShortcutRole.Toggle)
        {
            var other = role == ShortcutRole.Hold ? toggle : hold;
            if (binding.ConflictsWith(other)) return "Hold and tap shortcuts must be distinct.";
        }

        if (role != ShortcutRole.CopyAgain && binding.ConflictsWith(copyAgain)) return "This shortcut is already used by Paste Again.";
        if (role == ShortcutRole.CopyAgain)
        {
            if (binding.ConflictsWith(hold)) return "Paste Again cannot share a shortcut with Hold to Talk.";
            if (binding.ConflictsWith(toggle)) return "Paste Again cannot share a shortcut with Tap to Toggle.";
            if (commandModeManualActive && BindingCollides(binding, manualModifier)) return "Paste Again cannot share the Edit Mode modifier.";
        }

        return null;
    }

    public static string? ManualModifierCollisionMessage(CommandModeManualModifier modifier, ShortcutBinding hold, ShortcutBinding toggle, ShortcutBinding copyAgain)
    {
        var manual = modifier.ShortcutModifier();
        if (!hold.IsDisabled && hold.Modifiers.HasFlag(manual)) return "That modifier is already part of the hold shortcut.";
        if (!toggle.IsDisabled && toggle.Modifiers.HasFlag(manual)) return "That modifier is already part of the tap shortcut.";
        if (!copyAgain.IsDisabled && copyAgain.Modifiers.HasFlag(manual)) return "That modifier is already part of the Paste Again shortcut.";
        if (IsModifierKeyFor(hold, manual)) return "That modifier is already the hold shortcut.";
        if (IsModifierKeyFor(toggle, manual)) return "That modifier is already the tap shortcut.";
        if (IsModifierKeyFor(copyAgain, manual)) return "That modifier is already the Paste Again shortcut.";
        return null;
    }

    public static bool BindingCollides(ShortcutBinding binding, CommandModeManualModifier modifier)
    {
        if (binding.IsDisabled) return false;
        var manual = modifier.ShortcutModifier();
        return binding.Modifiers.HasFlag(manual) || IsModifierKeyFor(binding, manual);
    }

    public static bool IsModifierKeyFor(ShortcutBinding binding, ShortcutModifiers modifier) =>
        !binding.IsDisabled
        && binding.Kind == ShortcutBindingKind.ModifierKey
        && ShortcutBinding.ModifierForKeyCode(binding.KeyCode) == modifier;
}
