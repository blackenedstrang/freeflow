using System.Drawing;
using System.Text;
using FreeFlow.Core.Shortcuts;
using FreeFlow.Windows.Platform;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.UI;

/// <summary>Records a new shortcut from raw keyboard input (routed from the global hook).</summary>
internal sealed class ShortcutCaptureDialog : Form
{
    private readonly HotkeyManager _hotkeys;
    private readonly HashSet<ushort> _pressedModifiers = [];
    private readonly HashSet<ushort> _peakModifiers = [];
    private bool _nonModifierPressed;
    private readonly Label _prompt;

    public ShortcutCaptureDialog(HotkeyManager hotkeys, string roleTitle)
    {
        _hotkeys = hotkeys;
        Text = "Set " + roleTitle + " shortcut";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 150);
        Font = SystemFonts.MessageBoxFont ?? Font;
        _prompt = new Label
        {
            Text = "Press the key or key combination you want to use.\r\n\r\nA modifier on its own (e.g. Right Ctrl) is set when you release it.\r\nPress Esc to cancel.",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
        };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Dock = DockStyle.Bottom, Height = 32 };
        Controls.Add(_prompt);
        Controls.Add(cancel);
        CancelButton = cancel;
    }

    public ShortcutBinding? Result { get; private set; }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _hotkeys.BeginCapture(HandleKey);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _hotkeys.EndCapture();
        base.OnFormClosed(e);
    }

    private void HandleKey(RawKeyEvent e)
    {
        if (IsDisposed || DialogResult != DialogResult.None) return;
        var isModifier = ShortcutBinding.ModifierKeyCodes.Contains(e.VirtualKey);
        if (isModifier)
        {
            if (e.IsDown)
            {
                if (_pressedModifiers.Count == 0)
                {
                    _peakModifiers.Clear();
                    _nonModifierPressed = false;
                }

                _pressedModifiers.Add(e.VirtualKey);
                _peakModifiers.Add(e.VirtualKey);
                _prompt.Text = string.Join(" + ", _peakModifiers.Select(k => ShortcutBinding.ExactModifierDisplayLabel(k) ?? "?")) + " …";
                return;
            }

            _pressedModifiers.Remove(e.VirtualKey);
            if (!_nonModifierPressed && _peakModifiers.Contains(e.VirtualKey)
                && ShortcutCapture.FromModifierKeyCode(e.VirtualKey, _peakModifiers, allowBareModifier: true) is { } binding)
            {
                Finish(binding);
            }

            return;
        }

        if (!e.IsDown || e.IsRepeat) return;
        _nonModifierPressed = true;
        if (e.VirtualKey == 0x1B && _pressedModifiers.Count == 0)
        {
            DialogResult = DialogResult.Cancel;
            return;
        }

        if (ShortcutCapture.FromKey(e.VirtualKey, KeyLabel(e), _pressedModifiers) is { } keyBinding) Finish(keyBinding);
    }

    private void Finish(ShortcutBinding binding)
    {
        Result = binding;
        DialogResult = DialogResult.OK;
    }

    public static string KeyLabel(RawKeyEvent e)
    {
        var lParam = (e.ScanCode << 16) | (e.IsExtended ? 1 << 24 : 0);
        var builder = new StringBuilder(64);
        if (GetKeyNameText(lParam, builder, builder.Capacity) > 0) return builder.ToString();
        return $"Key 0x{e.VirtualKey:X2}";
    }
}

/// <summary>A drop-down for one shortcut role: presets, Disabled, the saved custom shortcut, and "Custom…".</summary>
internal sealed class ShortcutPicker : ComboBox
{
    private readonly HotkeyManager _hotkeys;
    private readonly ShortcutRole _role;
    private readonly bool _allowDisabled;
    private ShortcutBinding _value = ShortcutBinding.Disabled;
    private bool _updating;

    public ShortcutPicker(HotkeyManager hotkeys, ShortcutRole role, bool allowDisabled)
    {
        _hotkeys = hotkeys;
        _role = role;
        _allowDisabled = allowDisabled;
        DropDownStyle = ComboBoxStyle.DropDownList;
        Width = 260;
        SelectedIndexChanged += OnSelected;
    }

    public ShortcutBinding Value
    {
        get => _value;
        set
        {
            _value = value;
            if (value.IsCustom) SavedCustom = value;
            Rebuild();
        }
    }

    public ShortcutBinding? SavedCustom { get; set; }

    /// <summary>Validates a candidate; returns an error message to reject it.</summary>
    public Func<ShortcutBinding, string?>? Validate { get; set; }

    private sealed record Item(string Title, ShortcutBinding? Binding)
    {
        public override string ToString() => Title;
    }

    private void Rebuild()
    {
        _updating = true;
        Items.Clear();
        if (_allowDisabled) Items.Add(new Item("Disabled", ShortcutBinding.Disabled));
        foreach (var preset in Enum.GetValues<ShortcutPreset>())
        {
            var binding = preset.Binding();
            // The default toggle is Right Ctrl + Shift; show presets as-is plus the current value if different.
            Items.Add(new Item(preset.Title(), binding));
        }

        if (SavedCustom is { } custom && !Items.Cast<Item>().Any(i => i.Binding == custom)) Items.Add(new Item("Custom: " + custom.DisplayName, custom));
        if (!Items.Cast<Item>().Any(i => i.Binding == _value)) Items.Add(new Item(_value.DisplayName, _value));
        Items.Add(new Item("Custom…", null));
        SelectedItem = Items.Cast<Item>().First(i => i.Binding == _value);
        _updating = false;
    }

    private void OnSelected(object? sender, EventArgs e)
    {
        if (_updating || SelectedItem is not Item item) return;
        var candidate = item.Binding;
        if (candidate is null)
        {
            using var dialog = new ShortcutCaptureDialog(_hotkeys, _role.Title());
            candidate = dialog.ShowDialog(FindForm()) == DialogResult.OK ? dialog.Result : null;
        }

        if (candidate is not null && Validate?.Invoke(candidate) is { } error)
        {
            MessageBox.Show(FindForm(), error, "FreeFlow", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            candidate = null;
        }

        if (candidate is null)
        {
            Rebuild();
            return;
        }

        Value = candidate;
    }
}
