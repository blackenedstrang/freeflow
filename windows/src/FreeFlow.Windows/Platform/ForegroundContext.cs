using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Windows.Automation;
using FreeFlow.Core.Services;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

/// <summary>The window (and focused control) that was active when a dictation started.</summary>
internal sealed record ForegroundWindowInfo(IntPtr Window, IntPtr FocusedControl, uint ProcessId, uint ThreadId, string? AppName, string? ProcessName, string? WindowTitle)
{
    public Guid Identifier { get; } = Guid.NewGuid();
}

/// <summary>
/// Reads foreground-window metadata, the selected text (UI Automation) and screenshots.
/// Windows equivalent of the Accessibility / CGWindowList code in AppContextService.swift.
/// </summary>
internal static class ForegroundContext
{
    private const int MaxScreenshotDataUriLength = 500_000;
    private const int MaxSelectedTextLength = 50_000;
    private static readonly int OwnProcessId = Environment.ProcessId;

    public static ForegroundWindowInfo? Capture()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        var threadId = GetWindowThreadProcessId(hwnd, out var pid);
        var info = new GUITHREADINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<GUITHREADINFO>() };
        var focus = GetGUIThreadInfo(threadId, ref info) ? info.hwndFocus : IntPtr.Zero;
        var (appName, processName) = ProcessNames(pid);
        return new ForegroundWindowInfo(hwnd, focus, pid, threadId, appName, processName, WindowTitle(hwnd) ?? appName);
    }

    public static bool IsOwnProcess(ForegroundWindowInfo? info) => info is not null && info.ProcessId == OwnProcessId;

    public static string? WindowTitle(IntPtr hwnd)
    {
        var length = GetWindowTextLength(hwnd);
        if (length <= 0) return null;
        var builder = new StringBuilder(Math.Min(length + 1, 2048));
        GetWindowText(hwnd, builder, builder.Capacity);
        return TrimmedText(builder.ToString());
    }

    private static (string? AppName, string? ProcessName) ProcessNames(uint pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return (null, null);
        try
        {
            var builder = new StringBuilder(1024);
            var size = (uint)builder.Capacity;
            if (!QueryFullProcessImageName(handle, 0, builder, ref size)) return (null, null);
            var path = builder.ToString();
            var exe = Path.GetFileName(path);
            string? description = null;
            try
            {
                var version = FileVersionInfo.GetVersionInfo(path);
                description = TrimmedText(version.FileDescription) ?? TrimmedText(version.ProductName);
            }
            catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException or IOException)
            {
            }

            return (description ?? Path.GetFileNameWithoutExtension(path), exe);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// Selected text in the focused control via UI Automation, on a worker thread with a timeout so a
    /// hung target app cannot freeze FreeFlow. Returns null when nothing is selected or unsupported.
    /// </summary>
    public static Task<string?> SelectedTextAsync(TimeSpan timeout)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(ReadSelectedText());
            }
            catch (Exception)
            {
                completion.TrySetResult(null);
            }
        })
        { IsBackground = true, Name = "FreeFlow selection reader" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return completion.Task.WaitAsync(timeout).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null, TaskScheduler.Default);
    }

    private static string? ReadSelectedText()
    {
        var element = AutomationElement.FocusedElement;
        if (element is null || element.Current.ProcessId == OwnProcessId) return null;
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) || pattern is not TextPattern textPattern) return null;
        var builder = new StringBuilder();
        foreach (var range in textPattern.GetSelection())
        {
            builder.Append(range.GetText(MaxSelectedTextLength - builder.Length));
            if (builder.Length >= MaxSelectedTextLength) break;
        }

        var text = builder.ToString();
        return text.Length == 0 ? null : text;
    }

    public static string? TrimmedText(string? value)
    {
        if (value is null) return null;
        var trimmed = value.Trim().Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ');
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>Captures the given window (falls back to the full desktop when allowed). Port of captureActiveWindowScreenshot.</summary>
    public static (string? DataUrl, string? MimeType, string? Error) CaptureScreenshot(IntPtr window, int maxDimension, bool desktopFallbackEnabled)
    {
        try
        {
            var bounds = WindowBounds(window);
            if (bounds is { } rect)
            {
                using var image = CaptureScreenRect(rect);
                if (image is not null && EncodeDataUrl(image, maxDimension) is { } dataUrl) return (dataUrl, "image/jpeg", null);
            }

            if (!desktopFallbackEnabled)
            {
                return (null, null, "Active-window screenshot unavailable; full-desktop fallback is disabled in Settings.");
            }

            var virtualScreen = SystemInformation.VirtualScreen;
            using var desktop = CaptureScreenRect(virtualScreen);
            if (desktop is null) return (null, null, "Could not capture screenshot from the active window");
            using var cropped = CroppedWhitespace(desktop);
            var encoded = EncodeDataUrl(cropped ?? desktop, maxDimension);
            return encoded is null ? (null, null, "Could not capture screenshot within size limits") : (encoded, "image/jpeg", null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ExternalException or ArgumentException or OutOfMemoryException)
        {
            return (null, null, "Could not capture screenshot: " + ex.GetType().Name);
        }
    }

    private static Rectangle? WindowBounds(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindow(window) || IsIconic(window) || !IsWindowVisible(window)) return null;
        if (DwmGetWindowAttribute(window, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return null;
        RECT rect;
        if (DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) != 0
            && !GetWindowRect(window, out rect))
        {
            return null;
        }

        var bounds = Rectangle.Intersect(new Rectangle(rect.Left, rect.Top, rect.Width, rect.Height), SystemInformation.VirtualScreen);
        return bounds.Width < 16 || bounds.Height < 16 ? null : bounds;
    }

    private static Bitmap? CaptureScreenRect(Rectangle rect)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return null;
        var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format24bppRgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(rect.Location, Point.Empty, rect.Size, CopyPixelOperation.SourceCopy);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>JPEG data URL under the size cap, stepping quality then dimensions down. Port of convertImageToDataURL.</summary>
    internal static string? EncodeDataUrl(Image image, int maxDimension)
    {
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        foreach (var dimension in new[] { maxDimension, maxDimension * 3 / 4, maxDimension / 2 })
        {
            using var resized = Resized(image, dimension);
            foreach (var quality in new long[] { 50, 25, 12 })
            {
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                using var stream = new MemoryStream();
                (resized ?? image).Save(stream, codec, parameters);
                var base64 = Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
                if (base64.Length <= MaxScreenshotDataUriLength) return "data:image/jpeg;base64," + base64;
            }
        }

        return null;
    }

    private static Bitmap? Resized(Image image, int maxDimension)
    {
        if (image.Width <= maxDimension && image.Height <= maxDimension) return null;
        var scale = Math.Min((double)maxDimension / image.Width, (double)maxDimension / image.Height);
        var width = Math.Max(1, (int)(image.Width * scale));
        var height = Math.Max(1, (int)(image.Height * scale));
        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.DrawImage(image, 0, 0, width, height);
        return bitmap;
    }

    /// <summary>Crops near-white margins from a desktop capture. Port of croppedWhitespaceImage.</summary>
    private static unsafe Bitmap? CroppedWhitespace(Bitmap source)
    {
        const byte whiteThreshold = 245;
        var data = source.LockBits(new Rectangle(0, 0, source.Width, source.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        int minX = source.Width, minY = source.Height, maxX = -1, maxY = -1;
        try
        {
            for (var y = 0; y < source.Height; y++)
            {
                var row = (byte*)data.Scan0 + ((long)y * data.Stride);
                for (var x = 0; x < source.Width; x++)
                {
                    var pixel = row + (x * 3);
                    if (pixel[0] >= whiteThreshold && pixel[1] >= whiteThreshold && pixel[2] >= whiteThreshold) continue;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        finally
        {
            source.UnlockBits(data);
        }

        if (maxX < 0) return null;
        if (minX == 0 && minY == 0 && maxX == source.Width - 1 && maxY == source.Height - 1) return null;
        return source.Clone(new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1), PixelFormat.Format24bppRgb);
    }

    /// <summary>Builds the provider-facing snapshot; runs off the UI thread.</summary>
    public static async Task<ForegroundSnapshot> CollectAsync(ForegroundWindowInfo? info, Task<string?> selection, int maxDimension, bool desktopFallbackEnabled, CancellationToken ct)
    {
        if (info is null)
        {
            return new ForegroundSnapshot(null, null, null, null, null, null, "No foreground window");
        }

        var selected = TrimmedText(await selection.ConfigureAwait(false));
        ct.ThrowIfCancellationRequested();
        var screenshot = await Task.Run(() => CaptureScreenshot(info.Window, maxDimension, desktopFallbackEnabled), ct).ConfigureAwait(false);
        return new ForegroundSnapshot(info.AppName, info.ProcessName, info.WindowTitle, selected, screenshot.DataUrl, screenshot.MimeType, screenshot.Error);
    }
}

/// <summary>Moves keyboard focus back to a window (used for opt-in original-field insertion).</summary>
internal static class WindowActivation
{
    public static IntPtr Foreground => GetForegroundWindow();

    public static uint LastInputTick()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? info.dwTime : 0;
    }

    public static bool IsAlive(IntPtr window) => window != IntPtr.Zero && IsWindow(window) && IsWindowVisible(window);

    /// <summary>Brings a window to the foreground and verifies it actually got there.</summary>
    public static bool Activate(IntPtr window)
    {
        if (!IsAlive(window)) return false;
        if (GetForegroundWindow() == window) return true;
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread && AttachThreadInput(currentThread, foregroundThread, true);
        try
        {
            BringWindowToTop(window);
            SetForegroundWindow(window);
        }
        finally
        {
            if (attached) AttachThreadInput(currentThread, foregroundThread, false);
        }

        return GetForegroundWindow() == window;
    }
}
