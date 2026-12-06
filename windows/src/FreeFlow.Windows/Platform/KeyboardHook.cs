using System.ComponentModel;
using System.Runtime.InteropServices;
using FreeFlow.Core.Shortcuts;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

internal readonly record struct RawKeyEvent(ushort VirtualKey, ushort ScanCode, bool IsDown, bool IsRepeat, bool IsExtended);

/// <summary>
/// A WH_KEYBOARD_LL hook running on its own thread with its own message loop, so a busy UI
/// thread can never stall system keyboard input (Windows removes hooks that respond slowly).
/// The handler must return quickly; it decides synchronously whether to swallow the key.
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    /// <summary>Marker placed in dwExtraInfo of input FreeFlow injects, so the hook ignores its own keys.</summary>
    public static readonly UIntPtr InjectedMarker = new(0x46524545); // "FREE"

    private readonly Func<RawKeyEvent, bool> _handler;
    private readonly HashSet<ushort> _pressed = [];
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private LowLevelKeyboardProc? _proc;
    private readonly ManualResetEventSlim _started = new(false);
    private Exception? _startError;

    /// <param name="handler">Returns true to swallow the event.</param>
    public KeyboardHook(Func<RawKeyEvent, bool> handler)
    {
        _handler = handler;
    }

    public void Start()
    {
        if (_thread is not null) return;
        _started.Reset();
        _startError = null;
        _thread = new Thread(Run) { IsBackground = true, Name = "FreeFlow keyboard hook", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
        if (_startError is not null)
        {
            _thread = null;
            throw new InvalidOperationException("Global shortcut monitoring could not start.", _startError);
        }
    }

    public void Stop()
    {
        var thread = _thread;
        if (thread is null) return;
        PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(TimeSpan.FromSeconds(2));
        _thread = null;
    }

    public void Dispose()
    {
        Stop();
        _started.Dispose();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        _proc = HookProc;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
        {
            _startError = new Win32Exception(Marshal.GetLastWin32Error());
            _started.Set();
            return;
        }

        _started.Set();
        try
        {
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0)
            {
            }
        }
        finally
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
            lock (_pressed) _pressed.Clear();
        }
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            try
            {
                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (data.dwExtraInfo != InjectedMarker)
                {
                    var message = unchecked((int)wParam.ToInt64());
                    var isDown = message is WM_KEYDOWN or WM_SYSKEYDOWN;
                    var isUp = message is WM_KEYUP or WM_SYSKEYUP;
                    if (isDown || isUp)
                    {
                        var extended = (data.flags & LLKHF_EXTENDED) != 0;
                        var vk = NormalizeVirtualKey((ushort)data.vkCode, extended);
                        // AltGr sends a synthetic Left Ctrl (scan code 0x21D) before Right Alt; ignore it.
                        var isAltGrFakeCtrl = vk == VirtualKeys.LControl && data.scanCode == 0x21D;
                        if (!isAltGrFakeCtrl)
                        {
                            bool repeat;
                            lock (_pressed)
                            {
                                // A key-up can be missed (elevated window, secure desktop). The async state
                                // still reflects the previous event here, so "up" means this is a fresh press.
                                if (isDown && _pressed.Contains(vk) && (GetAsyncKeyState(vk) & 0x8000) == 0) _pressed.Remove(vk);
                                repeat = isDown && !_pressed.Add(vk);
                                if (isUp) _pressed.Remove(vk);
                            }

                            if (_handler(new RawKeyEvent(vk, (ushort)data.scanCode, isDown, repeat, extended)))
                            {
                                return 1;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Never let an exception escape into the OS input pipeline.
                System.Diagnostics.Debug.WriteLine("Keyboard hook handler failed: " + ex.GetType().Name);
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>Maps generic VK_SHIFT/VK_CONTROL/VK_MENU (sent by some injectors) to side-specific codes.</summary>
    private static ushort NormalizeVirtualKey(ushort vk, bool extended) => vk switch
    {
        0x10 => VirtualKeys.LShift,
        0x11 => extended ? VirtualKeys.RControl : VirtualKeys.LControl,
        0x12 => extended ? VirtualKeys.RMenu : VirtualKeys.LMenu,
        _ => vk,
    };
}
