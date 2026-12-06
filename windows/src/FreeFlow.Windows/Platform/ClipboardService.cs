using System.Runtime.InteropServices;
using System.Text;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

/// <summary>Saved clipboard contents (every HGLOBAL-backed format).</summary>
internal sealed class ClipboardSnapshot
{
    public ClipboardSnapshot(IReadOnlyList<(uint Format, byte[] Data)> entries, bool isComplete)
    {
        Entries = entries;
        IsComplete = isComplete;
    }

    public IReadOnlyList<(uint Format, byte[] Data)> Entries { get; }

    /// <summary>False when a format could not be copied (too large or unreadable); restoring would lose data.</summary>
    public bool IsComplete { get; }
}

internal sealed record PendingClipboardRestore(ClipboardSnapshot Snapshot, uint ExpectedSequenceNumber, string WrittenText);

/// <summary>
/// Clipboard access through the Win32 API. Writes can opt out of Windows clipboard history and
/// cloud sync (the Windows equivalent of the macOS transient pasteboard types), and the previous
/// clipboard can be restored after paste. Must be called on the UI (STA) thread.
/// </summary>
internal sealed class ClipboardService : IDisposable
{
    // Formats whose handle is not an HGLOBAL (GDI objects, metafiles) or that are synthesized by Windows.
    private static readonly HashSet<uint> UnsupportedFormats = [2 /*BITMAP*/, 3 /*METAFILEPICT*/, 9 /*PALETTE*/, 14 /*ENHMETAFILE*/, 0x0080 /*OWNERDISPLAY*/, 0x0082 /*DSPBITMAP*/, 0x008E /*DSPENHMETAFILE*/, 0x0083 /*DSPMETAFILEPICT*/];
    private const long MaxSnapshotBytes = 64L * 1024 * 1024;

    private readonly NativeWindow _owner = new();
    private readonly uint _excludeFromMonitoring = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private readonly uint _canIncludeInHistory = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private readonly uint _canUploadToCloud = RegisterClipboardFormat("CanUploadToCloudClipboard");

    public ClipboardService()
    {
        // A message-only window owns the clipboard while we write to it.
        _owner.CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
    }

    public uint SequenceNumber => GetClipboardSequenceNumber();

    public ClipboardSnapshot? TakeSnapshot()
    {
        if (!Open()) return null;
        try
        {
            var entries = new List<(uint, byte[])>();
            long total = 0;
            var complete = true;
            uint format = 0;
            while ((format = EnumClipboardFormats(format)) != 0)
            {
                if (UnsupportedFormats.Contains(format) || format is >= 0x0300 and <= 0x03FF /*GDIOBJ range*/) continue;
                var handle = GetClipboardData(format);
                if (handle == IntPtr.Zero)
                {
                    complete = false;
                    continue;
                }

                var size = (long)(ulong)GlobalSize(handle);
                if (size <= 0 || total + size > MaxSnapshotBytes)
                {
                    complete = false;
                    continue;
                }

                var pointer = GlobalLock(handle);
                if (pointer == IntPtr.Zero)
                {
                    complete = false;
                    continue;
                }
                try
                {
                    var data = new byte[size];
                    Marshal.Copy(pointer, data, 0, (int)size);
                    entries.Add((format, data));
                    total += size;
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }

            return new ClipboardSnapshot(entries, complete);
        }
        finally
        {
            CloseClipboard();
        }
    }

    public bool Restore(ClipboardSnapshot snapshot)
    {
        if (!Open()) return false;
        try
        {
            EmptyClipboard();
            foreach (var (format, data) in snapshot.Entries) SetBytes(format, data);
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Puts text on the clipboard; when excludeFromHistory, Windows clipboard history and cloud sync skip it.</summary>
    public bool WriteText(string text, bool excludeFromHistory)
    {
        if (!Open()) return false;
        try
        {
            EmptyClipboard();
            var ok = SetBytes(CF_UNICODETEXT, Encoding.Unicode.GetBytes(text + "\0"));
            if (excludeFromHistory)
            {
                SetBytes(_canIncludeInHistory, BitConverter.GetBytes(0));
                SetBytes(_canUploadToCloud, BitConverter.GetBytes(0));
                SetBytes(_excludeFromMonitoring, BitConverter.GetBytes(0));
            }

            return ok;
        }
        finally
        {
            CloseClipboard();
        }
    }

    public string? ReadText()
    {
        if (!Open()) return null;
        try
        {
            var handle = GetClipboardData(CF_UNICODETEXT);
            if (handle == IntPtr.Zero) return null;
            var pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringUni(pointer);
            }
            finally
            {
                GlobalUnlock(handle);
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    public void Dispose() => _owner.DestroyHandle();

    private bool Open()
    {
        // Other apps (and clipboard managers) hold the clipboard briefly; retry for ~300 ms.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(_owner.Handle)) return true;
            Thread.Sleep(30);
        }

        return false;
    }

    private static bool SetBytes(uint format, byte[] data)
    {
        var memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)Math.Max(data.Length, 1));
        if (memory == IntPtr.Zero) return false;
        var pointer = GlobalLock(memory);
        if (pointer == IntPtr.Zero)
        {
            GlobalFree(memory);
            return false;
        }

        Marshal.Copy(data, 0, pointer, data.Length);
        GlobalUnlock(memory);
        if (SetClipboardData(format, memory) == IntPtr.Zero)
        {
            GlobalFree(memory);
            return false;
        }

        return true; // The system owns the memory now.
    }
}
