using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using FreeFlow.Core.Audio;
using FreeFlow.Core.Settings;

namespace FreeFlow.E2E;

/// <summary>
/// Plays the user: starts FreeFlow against a fake provider with synthetic audio, dictates into Notepad
/// with simulated key presses, and checks the result through UI Automation. Synthetic data only.
/// </summary>
internal static class Program
{
    private const string ClipboardSentinel = "e2e-clipboard-sentinel";
    private static readonly List<string> Failures = [];
    private static string _artifacts = ".";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "update")
        {
            _artifacts = Path.GetFullPath(args.Length > 3 ? args[3] : "e2e-artifacts");
            Directory.CreateDirectory(_artifacts);
            UpdateScenario.Run(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
            return Finish();
        }

        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.WriteLine("usage: FreeFlow.E2E <path to FreeFlow.exe> [artifacts dir]");
            return 2;
        }

        var exe = Path.GetFullPath(args[0]);
        _artifacts = Path.GetFullPath(args.Length > 1 ? args[1] : "e2e-artifacts");
        Directory.CreateDirectory(_artifacts);
        var dataDir = Path.Combine(Path.GetTempPath(), "freeflow-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);

        using var provider = new FakeProvider();
        using var backup = new FakeProvider();
        Process? app = null;
        Process? notepad = null;
        try
        {
            Seed(dataDir, provider.BaseUrl, backup.BaseUrl);
            var audioPath = Path.Combine(dataDir, "synthetic.wav");
            File.WriteAllBytes(audioPath, SyntheticTone(seconds: 3));
            Clipboard.SetText(ClipboardSentinel);

            var notepadWindow = StartNotepad(out notepad);
            Check(notepadWindow != IntPtr.Zero, "Notepad window found");
            if (notepadWindow == IntPtr.Zero) return Finish();

            app = StartFreeFlow(exe, dataDir, audioPath);
            Thread.Sleep(4000);
            Check(!app.HasExited, "FreeFlow is still running 4 s after start");
            if (app.HasExited) return Finish();
            Check(!VisibleWindowTitles(app.Id).Contains("FreeFlow Setup"), "Setup window not shown (API key loaded from encrypted store)");

            // 1) Hold-to-talk dictation into Notepad.
            Focus(notepadWindow);
            Check(Native.GetForegroundWindow() == notepadWindow, "Notepad is the foreground window");
            var textBefore = NotepadText(notepadWindow);
            Native.Key(Native.VK_RCONTROL, down: true);
            Thread.Sleep(1800);
            Screenshot("1-recording");
            Check(HasVisibleToolWindow(app.Id), "Recording overlay is visible while holding Right Ctrl");
            Check(Native.GetForegroundWindow() == notepadWindow, "Overlay did not steal focus from Notepad");
            Native.Key(Native.VK_RCONTROL, down: false);

            var pasted = WaitUntil(TimeSpan.FromSeconds(30), () => NotepadText(notepadWindow).Contains(FakeProvider.CleanedText, StringComparison.Ordinal));
            Screenshot("2-after-paste");
            Check(pasted, $"Cleaned text was pasted into Notepad (Notepad has: \"{Shorten(NotepadText(notepadWindow))}\")");
            Check(provider.Transcriptions == 1, $"Exactly one transcription request (got {provider.Transcriptions})");
            Check(provider.Chats >= 1, $"Cleanup request sent (got {provider.Chats})");
            Check(provider.ContextRequests >= 1, $"Context request sent (got {provider.ContextRequests})");
            Check(provider.BadAuth == 0, $"Every request used the stored API key (bad auth: {provider.BadAuth})");
            Check(backup.Transcriptions == 0 && backup.Chats == 0, "Backup provider not used while the main provider works");

            var restored = WaitUntil(TimeSpan.FromSeconds(4), () => SafeClipboardText() == ClipboardSentinel);
            Check(restored, $"Clipboard restored after paste (clipboard has: \"{Shorten(SafeClipboardText() ?? "<null>")}\")");
            Check(WaitUntil(TimeSpan.FromSeconds(5), () => !HasVisibleToolWindow(app.Id)), "Overlay hidden after paste");

            // 2) Tap-to-toggle, then Esc cancels without transcribing or typing anything.
            var textAfterDictation = NotepadText(notepadWindow);
            Focus(notepadWindow);
            Native.Key(Native.VK_LSHIFT, down: true);
            Native.Key(Native.VK_RCONTROL, down: true);
            Thread.Sleep(150);
            Native.Key(Native.VK_RCONTROL, down: false);
            Native.Key(Native.VK_LSHIFT, down: false);
            Check(WaitUntil(TimeSpan.FromSeconds(5), () => HasVisibleToolWindow(app.Id)), "Overlay visible in toggle mode after Right Ctrl + Shift");
            Thread.Sleep(800);
            Native.Key(Native.VK_ESCAPE, down: true);
            Native.Key(Native.VK_ESCAPE, down: false);
            Check(WaitUntil(TimeSpan.FromSeconds(5), () => !HasVisibleToolWindow(app.Id)), "Esc cancelled the toggle recording");
            Thread.Sleep(1500);
            Check(provider.Transcriptions == 1, $"Cancelled recording was not transcribed (transcriptions: {provider.Transcriptions})");
            Check(NotepadText(notepadWindow) == textAfterDictation, "Cancelled recording typed nothing into Notepad");
            Screenshot("3-after-cancel");

            // 3) Main provider rate limited: the backup provider takes over and the text is still pasted.
            provider.RateLimitEverything = true;
            var beforeFailover = NotepadText(notepadWindow);
            Focus(notepadWindow);
            Native.Key(Native.VK_RCONTROL, down: true);
            Thread.Sleep(1800);
            Native.Key(Native.VK_RCONTROL, down: false);
            var failedOver = WaitUntil(TimeSpan.FromSeconds(30), () => CountOf(NotepadText(notepadWindow), FakeProvider.CleanedText) > CountOf(beforeFailover, FakeProvider.CleanedText));
            Screenshot("4-after-failover");
            Check(failedOver, "Text was pasted while the main provider was rate limited (backup took over)");
            Check(backup.Transcriptions == 1, $"Backup provider transcribed the audio (got {backup.Transcriptions})");
            Check(backup.Chats >= 1, $"Backup provider cleaned up the text (got {backup.Chats})");
            Check(backup.BadAuth == 0, "Backup provider received its own stored API key");
            provider.RateLimitEverything = false;

            // 4) A second instance refuses to start.
            using (var second = StartFreeFlow(exe, dataDir, audioPath))
            {
                Thread.Sleep(3000);
                var dialog = !second.HasExited && VisibleWindowTitles(second.Id).Contains("FreeFlow");
                Screenshot("5-second-instance");
                Check(dialog, "Second instance shows the 'already running' message");
                if (!second.HasExited) second.Kill();
            }

            Check(!app.HasExited, "First instance still running after the second was rejected");

            // 5) Storage: secrets and history are encrypted at rest.
            var settingsJson = File.ReadAllText(Path.Combine(dataDir, "settings.json"));
            Check(!settingsJson.Contains(FakeProvider.ApiKey, StringComparison.Ordinal), "settings.json contains no API key");
            var historyPath = Path.Combine(dataDir, "history.dat");
            Check(File.Exists(historyPath), "Run log was written");
            if (File.Exists(historyPath))
            {
                var history = File.ReadAllBytes(historyPath);
                Check(!Encoding.UTF8.GetString(history).Contains("Synthetic", StringComparison.Ordinal), "Run log is encrypted (no plaintext transcript)");
            }

            _ = textBefore;
        }
        catch (Exception ex)
        {
            Failures.Add("Unexpected test error: " + ex);
            Screenshot("error");
        }
        finally
        {
            if (app is { HasExited: false }) app.Kill();
            if (notepad is { HasExited: false }) notepad.Kill();
            app?.Dispose();
            notepad?.Dispose();
            foreach (var p in Process.GetProcessesByName("notepad")) TryKill(p);
            try
            {
                Directory.Delete(dataDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        return Finish();
    }

    private static int Finish()
    {
        Console.WriteLine(Failures.Count == 0 ? "E2E: all checks passed" : $"E2E: {Failures.Count} check(s) failed");
        foreach (var failure in Failures) Console.WriteLine("  - " + failure);
        return Failures.Count == 0 ? 0 : 1;
    }

    internal static void Check(bool condition, string description)
    {
        Console.WriteLine((condition ? "PASS " : "FAIL ") + description);
        if (!condition) Failures.Add(description);
    }

    internal static bool WaitUntil(TimeSpan timeout, Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (condition()) return true;
            Thread.Sleep(200);
            Application.DoEvents();
        }

        return condition();
    }

    private static string Shorten(string text) => text.Length > 120 ? text[..120] + "…" : text.ReplaceLineEndings(" ");

    internal static void TryKill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    // ---- Setup ----

    internal static void Seed(string dataDir, string baseUrl, string backupBaseUrl, bool updateChecks = false)
    {
        var store = new SettingsStore(dataDir, new DpapiForFreeFlow());
        var backup = new BackupProvider
        {
            Name = "Synthetic backup",
            TranscriptionBaseUrl = backupBaseUrl,
            TranscriptionModel = "synthetic-stt",
            ChatBaseUrl = backupBaseUrl,
            ChatModel = "synthetic-chat",
        };
        var settings = new AppSettings
        {
            HasCompletedSetup = true,
            ApiBaseUrl = baseUrl,
            ContextCaptureEnabled = true,
            AlertSoundsEnabled = false,
            AutomaticUpdateChecks = updateChecks, // Off: this scenario must not contact the real GitHub.
            BackupProviders = [backup],
        };
        store.SaveSettings(settings);
        store.SetSecret(SecretKeys.ApiKey, FakeProvider.ApiKey);
        store.SetSecret(SecretKeys.BackupProviderKey(backup.Id), FakeProvider.ApiKey);
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    /// <summary>3 s of a quiet 220 Hz tone: not silence and long enough to pass the minimum duration.</summary>
    private static byte[] SyntheticTone(double seconds)
    {
        const int rate = 16000;
        var samples = (int)(seconds * rate);
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(Math.Sin(2 * Math.PI * 220 * i / rate) * 3000);
            pcm[2 * i] = (byte)(value & 0xFF);
            pcm[(2 * i) + 1] = (byte)((value >> 8) & 0xFF);
        }

        return WavEncoder.Encode(pcm, rate);
    }

    private static Process StartFreeFlow(string exe, string dataDir, string audioPath)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        info.Environment["FREEFLOW_E2E"] = "1";
        info.Environment["FREEFLOW_DATA_DIR"] = dataDir;
        info.Environment["FREEFLOW_TEST_AUDIO"] = audioPath;
        return Process.Start(info)!;
    }

    private static IntPtr StartNotepad(out Process? process)
    {
        process = Process.Start(new ProcessStartInfo("notepad.exe") { UseShellExecute = true });
        var hwnd = IntPtr.Zero;
        WaitUntil(TimeSpan.FromSeconds(15), () => (hwnd = Native.FindWindow("Notepad", null)) != IntPtr.Zero);
        Thread.Sleep(1000);
        return hwnd;
    }

    // ---- Windows and UI Automation ----

    private static void Focus(IntPtr window)
    {
        Native.GetWindowRect(window, out var rect);
        Native.Click(rect.Left + ((rect.Right - rect.Left) / 2), rect.Top + ((rect.Bottom - rect.Top) / 2));
        Thread.Sleep(300);
        if (Native.GetForegroundWindow() != window) Native.SetForegroundWindow(window);
        Thread.Sleep(300);
    }

    private static string NotepadText(IntPtr window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window);
            var condition = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            var editor = root.FindFirst(TreeScope.Descendants, condition);
            if (editor is null) return "";
            if (editor.TryGetCurrentPattern(TextPattern.Pattern, out var text)) return ((TextPattern)text).DocumentRange.GetText(-1);
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern, out var value)) return ((ValuePattern)value).Current.Value;
        }
        catch (ElementNotAvailableException)
        {
        }

        return "";
    }

    private static string? SafeClipboardText()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return Clipboard.ContainsText() ? Clipboard.GetText() : null;
            }
            catch (ExternalException)
            {
                Thread.Sleep(100);
            }
        }

        return null;
    }

    internal static List<IntPtr> VisibleWindows(int processId)
    {
        var result = new List<IntPtr>();
        Native.EnumWindows((hwnd, _) =>
        {
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == processId && Native.IsWindowVisible(hwnd)) result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    internal static List<string> VisibleWindowTitles(int processId) =>
        VisibleWindows(processId).Select(hwnd =>
        {
            var builder = new StringBuilder(256);
            Native.GetWindowText(hwnd, builder, builder.Capacity);
            return builder.ToString();
        }).ToList();

    /// <summary>The recording overlay is FreeFlow's only visible tool window.</summary>
    private static bool HasVisibleToolWindow(int processId) =>
        VisibleWindows(processId).Any(hwnd => (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & Native.WS_EX_TOOLWINDOW) != 0);

    /// <summary>Saves the desktop for the CI artifact. FreeFlow's overlay is excluded from capture by design.</summary>
    internal static void Screenshot(string name)
    {
        try
        {
            var bounds = SystemInformation.VirtualScreen;
            using var bitmap = new Bitmap(bounds.Width, bounds.Height);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            bitmap.Save(Path.Combine(_artifacts, name + ".png"), ImageFormat.Png);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"screenshot {name} failed: {ex.Message}");
        }
    }
}

/// <summary>Same DPAPI scheme as FreeFlow's DpapiProtector, so the seeded API key is readable by the app.</summary>
internal sealed class DpapiForFreeFlow : ISecretProtector
{
    private static readonly byte[] Entropy = "FreeFlow.Windows/secrets/v1"u8.ToArray();

    public byte[] Protect(byte[] plaintext) => Native.Protect(plaintext, Entropy);

    public byte[] Unprotect(byte[] ciphertext) => throw new NotSupportedException();
}

internal static class Native
{
    public const ushort VK_RCONTROL = 0xA3;
    public const ushort VK_LSHIFT = 0xA0;
    public const ushort VK_ESCAPE = 0x1B;
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x80;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x1;
    private const uint KEYEVENTF_KEYUP = 0x2;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x2;
    private const uint MOUSEEVENTF_LEFTUP = 0x4;

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    public static void Key(ushort vk, bool down)
    {
        var flags = down ? 0u : KEYEVENTF_KEYUP;
        if (vk == VK_RCONTROL) flags |= KEYEVENTF_EXTENDEDKEY;
        var input = new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = flags } } };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
        Thread.Sleep(30);
    }

    public static void Click(int x, int y)
    {
        SetCursorPos(x, y);
        var down = new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } };
        var up = new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } } };
        SendInput(2, [down, up], Marshal.SizeOf<INPUT>());
    }

    public static byte[] Protect(byte[] plaintext, byte[] entropy)
    {
        var input = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        var salt = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var inBlob = new DATA_BLOB { cbData = plaintext.Length, pbData = input.AddrOfPinnedObject() };
            var saltBlob = new DATA_BLOB { cbData = entropy.Length, pbData = salt.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "FreeFlow", ref saltBlob, IntPtr.Zero, IntPtr.Zero, 1, out var outBlob))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            LocalFree(outBlob.pbData);
            return result;
        }
        finally
        {
            input.Free();
            salt.Free();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint code, uint mapType);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int processId);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

    [DllImport("user32.dll")]
    public static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB dataIn, string? description, ref DATA_BLOB entropy, IntPtr reserved, IntPtr prompt, int flags, out DATA_BLOB dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
