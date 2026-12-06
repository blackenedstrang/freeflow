using System.Runtime.InteropServices;
using FreeFlow.Core.Shortcuts;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

/// <summary>Synthesizes keyboard input (Ctrl+V, Enter). All injected events carry FreeFlow's marker.</summary>
internal static class InputInjector
{
    private const ushort VkControl = 0x11;
    private const ushort VkV = 0x56;

    public static bool SendPaste() => Send(
        Key(VkControl, false), Key(VkV, false), Key(VkV, true), Key(VkControl, true));

    public static bool SendEnter() => Send(Key(VirtualKeys.Return, false), Key(VirtualKeys.Return, true));

    public static void SendMaskKey(ushort vk) => Send(Key(vk, false), Key(vk, true));

    private static INPUT Key(ushort vk, bool up)
    {
        var flags = up ? KEYEVENTF_KEYUP : 0;
        if (vk is VirtualKeys.RControl or VirtualKeys.RMenu or VirtualKeys.LWin or VirtualKeys.RWin) flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            u = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = (ushort)MapVirtualKey(vk, 0),
                    dwFlags = flags,
                    dwExtraInfo = KeyboardHook.InjectedMarker,
                },
            },
        };
    }

    private static bool Send(params INPUT[] inputs)
    {
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }
}
