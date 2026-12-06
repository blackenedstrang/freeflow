using System.Runtime.InteropServices;

namespace FreeFlow.Windows.Platform;

/// <summary>
/// Mutes the default playback device during dictation (opt-in) and restores it afterwards,
/// only if FreeFlow itself muted it. Uses the Core Audio endpoint volume API.
/// </summary>
internal sealed class SystemAudioMuter
{
    private bool _mutedByUs;

    public void MuteIfNeeded()
    {
        try
        {
            var volume = DefaultEndpointVolume();
            if (volume is null) return;
            Marshal.ThrowExceptionForHR(volume.GetMute(out var muted));
            if (muted) return; // Already muted by the user: leave it alone and do not unmute later.
            Marshal.ThrowExceptionForHR(volume.SetMute(true, Guid.Empty));
            _mutedByUs = true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            _mutedByUs = false;
        }
    }

    public void RestoreIfNeeded()
    {
        if (!_mutedByUs) return;
        _mutedByUs = false;
        try
        {
            DefaultEndpointVolume()?.SetMute(false, Guid.Empty);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
        }
    }

    private static IAudioEndpointVolume? DefaultEndpointVolume()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var device) != 0 || device is null) return null;
        var iid = typeof(IAudioEndpointVolume).GUID;
        if (device.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out var obj) != 0) return null;
        return obj as IAudioEndpointVolume;
    }

    private enum EDataFlow
    {
        eRender = 0,
    }

    private enum ERole
    {
        eMultimedia = 1,
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? endpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? interfacePointer);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
