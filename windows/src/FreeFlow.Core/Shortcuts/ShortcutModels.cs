using System.Text.Json.Serialization;

namespace FreeFlow.Core.Shortcuts;

/// <summary>Logical modifiers. Windows has no Fn key visible to software, so Win replaces Cmd and Fn.</summary>
[Flags]
public enum ShortcutModifiers
{
    None = 0,
    Win = 1 << 0,
    Control = 1 << 1,
    Alt = 1 << 2,
    Shift = 1 << 3,
}

public enum ShortcutBindingKind
{
    Disabled,
    Key,
    ModifierKey,
}

public enum RecordingTriggerMode
{
    Hold,
    Toggle,
}

public enum ShortcutRole
{
    Hold,
    Toggle,
    CopyAgain,
}

public enum ShortcutEvent
{
    HoldActivated,
    HoldDeactivated,
    ToggleActivated,
    ToggleDeactivated,
    CopyAgainTriggered,
}

public enum ShortcutPreset
{
    RightCtrl,
    RightAlt,
    F8,
}

public enum CommandModeStyle
{
    Automatic,
    Manual,
}

public enum CommandModeManualModifier
{
    Control,
    Alt,
    Shift,
    Win,
}

public static class ShortcutExtensions
{
    public static string BadgeTitle(this RecordingTriggerMode mode) => mode == RecordingTriggerMode.Hold ? "Hold" : "Tap";

    public static string Title(this ShortcutRole role) => role switch
    {
        ShortcutRole.Hold => "Hold to Talk",
        ShortcutRole.Toggle => "Tap to Toggle",
        _ => "Paste Again",
    };

    public static string Title(this ShortcutPreset preset) => preset switch
    {
        ShortcutPreset.RightCtrl => "Right Ctrl",
        ShortcutPreset.RightAlt => "Right Alt",
        _ => "F8",
    };

    public static ShortcutBinding Binding(this ShortcutPreset preset) => preset switch
    {
        ShortcutPreset.RightCtrl => new ShortcutBinding(VirtualKeys.RControl, "Right Ctrl", ShortcutModifiers.None, ShortcutBindingKind.ModifierKey, preset),
        ShortcutPreset.RightAlt => new ShortcutBinding(VirtualKeys.RMenu, "Right Alt", ShortcutModifiers.None, ShortcutBindingKind.ModifierKey, preset),
        _ => new ShortcutBinding(VirtualKeys.F8, "F8", ShortcutModifiers.None, ShortcutBindingKind.Key, preset),
    };

    public static string Title(this CommandModeManualModifier modifier) => modifier switch
    {
        CommandModeManualModifier.Control => "Ctrl",
        CommandModeManualModifier.Alt => "Alt",
        CommandModeManualModifier.Shift => "Shift",
        _ => "Win",
    };

    public static ShortcutModifiers ShortcutModifier(this CommandModeManualModifier modifier) => modifier switch
    {
        CommandModeManualModifier.Control => ShortcutModifiers.Control,
        CommandModeManualModifier.Alt => ShortcutModifiers.Alt,
        CommandModeManualModifier.Shift => ShortcutModifiers.Shift,
        _ => ShortcutModifiers.Win,
    };

    public static IEnumerable<string> OrderedDisplayNames(this ShortcutModifiers modifiers)
    {
        if (modifiers.HasFlag(ShortcutModifiers.Control)) yield return "Ctrl";
        if (modifiers.HasFlag(ShortcutModifiers.Alt)) yield return "Alt";
        if (modifiers.HasFlag(ShortcutModifiers.Shift)) yield return "Shift";
        if (modifiers.HasFlag(ShortcutModifiers.Win)) yield return "Win";
    }
}

/// <summary>Windows virtual-key codes used by the shortcut core.</summary>
public static class VirtualKeys
{
    public const ushort Escape = 0x1B;
    public const ushort Return = 0x0D;
    public const ushort F8 = 0x77;
    public const ushort LWin = 0x5B;
    public const ushort RWin = 0x5C;
    public const ushort LShift = 0xA0;
    public const ushort RShift = 0xA1;
    public const ushort LControl = 0xA2;
    public const ushort RControl = 0xA3;
    public const ushort LMenu = 0xA4;
    public const ushort RMenu = 0xA5;
}

public sealed record ShortcutConfiguration(
    ShortcutBinding Hold,
    ShortcutBinding Toggle,
    ShortcutBinding CopyAgain,
    ShortcutModifiers PermittedAdditionalExactMatchModifiers = ShortcutModifiers.None)
{
    public static readonly ShortcutConfiguration Disabled = new(ShortcutBinding.Disabled, ShortcutBinding.Disabled, ShortcutBinding.Disabled);
}

/// <summary>
/// A shortcut: a key (with modifiers) or a modifier key alone. Port of ShortcutBinding in
/// Sources/ShortcutCore/ShortcutModels.swift using Windows virtual-key codes.
/// </summary>
public sealed class ShortcutBinding : IEquatable<ShortcutBinding>
{
    [JsonConstructor]
    public ShortcutBinding(
        ushort keyCode,
        string keyDisplay,
        ShortcutModifiers modifiers,
        ShortcutBindingKind kind,
        ShortcutPreset? preset,
        IReadOnlyCollection<ushort>? exactModifierKeyCodes = null)
    {
        KeyCode = keyCode;
        KeyDisplay = keyDisplay;
        Modifiers = modifiers;
        Kind = kind;
        Preset = preset;
        ExactModifierKeyCodes = exactModifierKeyCodes is null ? null : new SortedSet<ushort>(exactModifierKeyCodes);
    }

    public ushort KeyCode { get; }
    public string KeyDisplay { get; }
    public ShortcutModifiers Modifiers { get; }
    public ShortcutBindingKind Kind { get; }
    public ShortcutPreset? Preset { get; }
    public IReadOnlyCollection<ushort>? ExactModifierKeyCodes { get; }

    [JsonIgnore] public SortedSet<ushort>? ExactSet => (SortedSet<ushort>?)ExactModifierKeyCodes;

    public static readonly ShortcutBinding Disabled = new(0, "Disabled", ShortcutModifiers.None, ShortcutBindingKind.Disabled, null);
    public static ShortcutBinding DefaultHold => ShortcutPreset.RightCtrl.Binding();
    public static ShortcutBinding DefaultToggle => ShortcutPreset.RightCtrl.Binding().WithAddedModifiers(ShortcutModifiers.Shift);

    public static readonly IReadOnlySet<ushort> ModifierKeyCodes = new HashSet<ushort>
    {
        VirtualKeys.LControl, VirtualKeys.RControl, VirtualKeys.LMenu, VirtualKeys.RMenu,
        VirtualKeys.LShift, VirtualKeys.RShift, VirtualKeys.LWin, VirtualKeys.RWin,
    };

    private static readonly (ShortcutModifiers Logical, ushort[] KeyCodes)[] ModifierKeyCodeMatchSpecs =
    [
        (ShortcutModifiers.Win, [VirtualKeys.LWin, VirtualKeys.RWin]),
        (ShortcutModifiers.Control, [VirtualKeys.LControl, VirtualKeys.RControl]),
        (ShortcutModifiers.Alt, [VirtualKeys.LMenu, VirtualKeys.RMenu]),
        (ShortcutModifiers.Shift, [VirtualKeys.LShift, VirtualKeys.RShift]),
    ];

    private static readonly ushort[] ModifierDisplayOrder =
    [
        VirtualKeys.LControl, VirtualKeys.RControl, VirtualKeys.LMenu, VirtualKeys.RMenu,
        VirtualKeys.LShift, VirtualKeys.RShift, VirtualKeys.LWin, VirtualKeys.RWin,
    ];

    private static readonly (ShortcutModifiers Logical, string Generic, (ushort Code, string Name)[] Exact)[] ModifierDisplaySpecs =
    [
        (ShortcutModifiers.Control, "Ctrl", [(VirtualKeys.LControl, "Left Ctrl"), (VirtualKeys.RControl, "Right Ctrl")]),
        (ShortcutModifiers.Alt, "Alt", [(VirtualKeys.LMenu, "Left Alt"), (VirtualKeys.RMenu, "Right Alt")]),
        (ShortcutModifiers.Shift, "Shift", [(VirtualKeys.LShift, "Left Shift"), (VirtualKeys.RShift, "Right Shift")]),
        (ShortcutModifiers.Win, "Win", [(VirtualKeys.LWin, "Left Win"), (VirtualKeys.RWin, "Right Win")]),
    ];

    [JsonIgnore]
    public string Id
    {
        get
        {
            var exact = string.Join(",", OrderedExactModifierKeyCodes(ExactSet ?? []));
            return $"{Kind}:{KeyCode}:{(int)Modifiers}:{Preset?.ToString() ?? "custom"}:{exact}";
        }
    }

    [JsonIgnore]
    public string DisplayName => IsDisabled ? "Disabled" : string.Join(" + ", ModifierDisplayNames.Append(PrimaryDisplayName));

    [JsonIgnore] public string SelectionTitle => Preset?.Title() ?? DisplayName;
    [JsonIgnore] public bool IsCustom => Preset is null && !IsDisabled;
    [JsonIgnore] public bool IsDisabled => Kind == ShortcutBindingKind.Disabled;
    [JsonIgnore] public int SpecificityScore => ModifierDisplayNames.Count;

    [JsonIgnore]
    public IReadOnlyList<string> ModifierDisplayNames => ModifierDisplayNamesFor(Modifiers, DisplayedExactModifierKeyCodes);

    private string PrimaryDisplayName =>
        Kind == ShortcutBindingKind.ModifierKey && ExactModifierDisplayLabel(KeyCode) is { } label ? label : KeyDisplay;

    private SortedSet<ushort>? DisplayedExactModifierKeyCodes
    {
        get
        {
            if (ExactSet is null) return null;
            var filtered = new SortedSet<ushort>(ExactSet);
            if (Kind == ShortcutBindingKind.ModifierKey) filtered.Remove(KeyCode);
            return NormalizedExactModifierKeyCodes(filtered);
        }
    }

    public ShortcutBinding WithAddedModifiers(ShortcutModifiers extra)
    {
        if (IsDisabled) return this;
        SortedSet<ushort>? exact = ExactSet;
        if (exact is { Count: > 0 })
        {
            var union = new SortedSet<ushort>(exact);
            union.UnionWith(ExactModifierKeyCodesPreservingSides(extra));
            exact = NormalizedExactModifierKeyCodes(union);
        }

        return new ShortcutBinding(KeyCode, KeyDisplay, Modifiers | extra, Kind, Preset, exact);
    }

    public ShortcutBinding NormalizedForStorageMigration()
    {
        var normalizedExact = NormalizedExactModifierKeyCodes(ExactSet);
        var extra = new SortedSet<ushort>(normalizedExact ?? []);
        if (Kind == ShortcutBindingKind.ModifierKey) extra.Remove(KeyCode);
        var normalizedModifiers = Modifiers | ModifiersFor(extra);
        if (SetEquals(normalizedExact, ExactSet) && normalizedModifiers == Modifiers) return this;
        return new ShortcutBinding(KeyCode, KeyDisplay, normalizedModifiers, Kind, Preset, normalizedExact);
    }

    public bool ConflictsWith(ShortcutBinding other)
    {
        if (IsDisabled || other.IsDisabled) return false;
        if (Kind != other.Kind || KeyCode != other.KeyCode) return false;
        var ordered = ModifierKeyCodes.Order().ToArray();
        for (var mask = 0; mask < 1 << ordered.Length; mask++)
        {
            var pressed = new HashSet<ushort>();
            for (var i = 0; i < ordered.Length; i++)
            {
                if ((mask & (1 << i)) != 0) pressed.Add(ordered[i]);
            }

            if (IsActiveFor(pressed) && other.IsActiveFor(pressed) && SpecificityScore == other.SpecificityScore) return true;
        }

        return false;
    }

    private bool IsActiveFor(IReadOnlySet<ushort> pressedModifierKeyCodes)
    {
        var current = ModifiersFor(pressedModifierKeyCodes);
        if ((current & Modifiers) != Modifiers) return false;
        if (ExactSet is not null && !ExactModifierKeyCodesMatch(pressedModifierKeyCodes, ExactSet)) return false;
        return Kind switch
        {
            ShortcutBindingKind.Key => true,
            ShortcutBindingKind.ModifierKey => pressedModifierKeyCodes.Contains(KeyCode),
            _ => false,
        };
    }

    public static ShortcutModifiers? LogicalModifier(ushort keyCode) => keyCode switch
    {
        VirtualKeys.LWin or VirtualKeys.RWin => ShortcutModifiers.Win,
        VirtualKeys.LControl or VirtualKeys.RControl => ShortcutModifiers.Control,
        VirtualKeys.LMenu or VirtualKeys.RMenu => ShortcutModifiers.Alt,
        VirtualKeys.LShift or VirtualKeys.RShift => ShortcutModifiers.Shift,
        _ => null,
    };

    /// <summary>Maps a modifier-key code to its modifier mask; null for other keys.</summary>
    public static ShortcutModifiers? ModifierForKeyCode(ushort keyCode) => LogicalModifier(keyCode);

    public static ShortcutModifiers ModifiersFor(IEnumerable<ushort> pressedModifierKeyCodes)
    {
        var modifiers = ShortcutModifiers.None;
        foreach (var keyCode in pressedModifierKeyCodes)
        {
            if (LogicalModifier(keyCode) is { } modifier) modifiers |= modifier;
        }

        return modifiers;
    }

    public static IReadOnlySet<ushort> ExactModifierKeyCodesPreservingSides(ShortcutModifiers modifiers)
    {
        var keyCodes = new HashSet<ushort>();
        foreach (var (logical, codes) in ModifierKeyCodeMatchSpecs)
        {
            if (modifiers.HasFlag(logical)) keyCodes.UnionWith(codes);
        }

        return keyCodes;
    }

    public static IReadOnlySet<ushort> MatchingModifierKeyCodes(ShortcutModifiers modifiers) =>
        ModifierKeyCodes.Where(k => LogicalModifier(k) is { } m && modifiers.HasFlag(m)).ToHashSet();

    public static string? ExactModifierDisplayLabel(ushort keyCode) => keyCode switch
    {
        VirtualKeys.LControl => "Left Ctrl",
        VirtualKeys.RControl => "Right Ctrl",
        VirtualKeys.LMenu => "Left Alt",
        VirtualKeys.RMenu => "Right Alt",
        VirtualKeys.LShift => "Left Shift",
        VirtualKeys.RShift => "Right Shift",
        VirtualKeys.LWin => "Left Win",
        VirtualKeys.RWin => "Right Win",
        _ => null,
    };

    public static SortedSet<ushort>? NormalizedExactModifierKeyCodes(IEnumerable<ushort>? exact)
    {
        if (exact is null) return null;
        var normalized = new SortedSet<ushort>(exact.Where(ModifierKeyCodes.Contains));
        return normalized.Count == 0 ? null : normalized;
    }

    public static IEnumerable<ushort> OrderedExactModifierKeyCodes(IEnumerable<ushort> exact)
    {
        var set = exact.ToHashSet();
        return ModifierDisplayOrder.Where(set.Contains);
    }

    public static bool ExactModifierKeyCodesMatch(
        IReadOnlySet<ushort> pressedModifierKeyCodes,
        IEnumerable<ushort> exactModifierKeyCodes,
        ShortcutModifiers permittedAdditionalExactMatchModifiers = ShortcutModifiers.None)
    {
        var normalized = NormalizedExactModifierKeyCodes(exactModifierKeyCodes) ?? [];
        foreach (var (logical, codes) in ModifierKeyCodeMatchSpecs)
        {
            var exactCodes = codes.Where(normalized.Contains).ToHashSet();
            var pressedCodes = codes.Where(pressedModifierKeyCodes.Contains).ToHashSet();
            if (exactCodes.Count == 0)
            {
                if (pressedCodes.Count != 0 && !permittedAdditionalExactMatchModifiers.HasFlag(logical)) return false;
                continue;
            }

            if (exactCodes.Count == codes.Length)
            {
                if (pressedCodes.Count == 0 || !pressedCodes.IsSubsetOf(exactCodes)) return false;
            }
            else if (!pressedCodes.SetEquals(exactCodes))
            {
                return false;
            }
        }

        return true;
    }

    public static IReadOnlyList<string> ModifierDisplayNamesFor(ShortcutModifiers modifiers, IEnumerable<ushort>? exactModifierKeyCodes)
    {
        var normalized = NormalizedExactModifierKeyCodes(exactModifierKeyCodes) ?? [];
        var names = new List<string>();
        foreach (var (logical, generic, exact) in ModifierDisplaySpecs)
        {
            var matching = exact.Count(e => normalized.Contains(e.Code));
            if (matching == exact.Length)
            {
                names.Add(generic);
                continue;
            }

            var exactNames = exact.Where(e => normalized.Contains(e.Code)).Select(e => e.Name).ToList();
            if (exactNames.Count != 0) names.AddRange(exactNames);
            else if (modifiers.HasFlag(logical)) names.Add(generic);
        }

        return names;
    }

    private static bool SetEquals(IEnumerable<ushort>? a, IEnumerable<ushort>? b)
    {
        if (a is null || b is null) return a is null && b is null;
        return a.ToHashSet().SetEquals(b);
    }

    public bool Equals(ShortcutBinding? other) =>
        other is not null
        && KeyCode == other.KeyCode
        && KeyDisplay == other.KeyDisplay
        && Modifiers == other.Modifiers
        && Kind == other.Kind
        && Preset == other.Preset
        && SetEquals(ExactModifierKeyCodes, other.ExactModifierKeyCodes);

    public override bool Equals(object? obj) => obj is ShortcutBinding other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(KeyCode, Modifiers, Kind, Preset, ExactModifierKeyCodes?.Count ?? -1);

    public static bool operator ==(ShortcutBinding? left, ShortcutBinding? right) => left?.Equals(right) ?? right is null;

    public static bool operator !=(ShortcutBinding? left, ShortcutBinding? right) => !(left == right);

    public override string ToString() => DisplayName;
}
