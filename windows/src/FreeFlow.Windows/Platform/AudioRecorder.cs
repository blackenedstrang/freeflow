using System.Runtime.InteropServices;
using FreeFlow.Core.Audio;
using static FreeFlow.Windows.Native.NativeMethods;

namespace FreeFlow.Windows.Platform;

internal sealed record AudioDevice(string Id, string Name);

internal sealed class AudioRecorderException : Exception
{
    public AudioRecorderException(string message) : base(message) { }
}

internal sealed record RecordingResult(byte[] Pcm16, TimeSpan Duration, bool IsDigitalSilence)
{
    public byte[] ToWav() => WavEncoder.Encode(Pcm16, AudioRecorder.SampleRate);
}

/// <summary>
/// Records 16 kHz mono PCM16 from a microphone with the waveIn API. All waveIn calls happen on a
/// dedicated capture thread (event-driven), which avoids the classic waveIn callback deadlocks.
/// </summary>
internal sealed class AudioRecorder : IDisposable
{
    public const int SampleRate = 16000;
    private const int BufferMilliseconds = 50;
    private const int BufferCount = 8;
    private const int BytesPerBuffer = SampleRate * 2 * BufferMilliseconds / 1000;
    private static readonly int HeaderSize = Marshal.SizeOf<WAVEHDR>();

    private readonly Lock _lock = new();
    private Thread? _thread;
    private volatile bool _stopRequested;
    private volatile bool _discard;
    private AutoResetEvent? _event;
    private MemoryStream _captured = new();
    private TaskCompletionSource<bool>? _opened;
    private TaskCompletionSource<RecordingResult?>? _finished;
    private bool _anyNonZeroSample;

    /// <summary>Raised on the capture thread with each buffer's RMS (0..1).</summary>
    public event Action<float>? LevelAvailable;

    /// <summary>Raised on the capture thread with raw 16 kHz PCM16 chunks (for realtime streaming).</summary>
    public event Action<byte[]>? SamplesAvailable;

    /// <summary>
    /// End-to-end test mode only: when set, this PCM (16 kHz mono PCM16) is played back in real time
    /// instead of opening a microphone. Never set in normal use.
    /// </summary>
    public byte[]? TestInputPcm { get; init; }

    public bool IsRecording
    {
        get { lock (_lock) return _thread is not null; }
    }

    public static IReadOnlyList<AudioDevice> ListDevices()
    {
        return AudioDeviceIds.Assign(DeviceNames().Select(d => d.Name).ToList())
            .Select(d => new AudioDevice(d.Id, d.DisplayName))
            .ToList();
    }

    private static List<(int Index, string Name)> DeviceNames()
    {
        var devices = new List<(int, string)>();
        var count = waveInGetNumDevs();
        for (var i = 0; i < count; i++)
        {
            if (waveInGetDevCaps(i, out var caps, Marshal.SizeOf<WAVEINCAPS>()) == MMSYSERR_NOERROR)
            {
                devices.Add((i, caps.szPname?.Trim() is { Length: > 0 } name ? name : $"Microphone {i + 1}"));
            }
        }

        return devices;
    }

    /// <summary>Opens the microphone and starts capturing. Completes once audio is flowing or throws.</summary>
    public async Task StartAsync(string deviceId)
    {
        // A cancelled capture may still be shutting down; give it a moment instead of failing.
        Task? stopping;
        lock (_lock) stopping = _thread is not null && _stopRequested ? _finished?.Task : null;
        if (stopping is not null)
        {
            try
            {
                await stopping.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new AudioRecorderException("The microphone is still closing. Try again.");
            }
        }

        Task opened;
        lock (_lock)
        {
            if (_thread is not null) throw new AudioRecorderException("Already recording.");
            _stopRequested = false;
            _discard = false;
            _anyNonZeroSample = false;
            _captured = new MemoryStream();
            _opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _finished = new TaskCompletionSource<RecordingResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _event = new AutoResetEvent(false);
            var deviceIndex = ResolveDeviceIndex(deviceId);
            _thread = new Thread(() => { if (TestInputPcm is { } pcm) TestCaptureLoop(pcm); else CaptureLoop(deviceIndex); }) { IsBackground = true, Name = "FreeFlow audio capture", Priority = ThreadPriority.Highest };
            _thread.Start();
            opened = _opened.Task;
        }

        await opened.ConfigureAwait(false);
    }

    /// <summary>Stops recording and returns the captured audio (null if nothing was captured).</summary>
    public Task<RecordingResult?> StopAsync()
    {
        TaskCompletionSource<RecordingResult?>? finished;
        lock (_lock)
        {
            finished = _finished;
            if (_thread is null || finished is null) return Task.FromResult<RecordingResult?>(null);
            _stopRequested = true;
            _event?.Set();
        }

        return finished.Task;
    }

    /// <summary>Stops recording and throws the audio away.</summary>
    public void Cancel()
    {
        lock (_lock)
        {
            if (_thread is null) return;
            _discard = true;
            _stopRequested = true;
            _event?.Set();
        }
    }

    public void Dispose() => Cancel();

    private static IntPtr ResolveDeviceIndex(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return WAVE_MAPPER;
        var devices = DeviceNames();
        var position = AudioDeviceIds.IndexOf(devices.Select(d => d.Name).ToList(), deviceId);
        if (position >= 0) return devices[position].Index;
        return WAVE_MAPPER; // Selected device is gone: fall back to the system default.
    }

    private void CaptureLoop(IntPtr deviceIndex)
    {
        var handle = IntPtr.Zero;
        var headers = new IntPtr[BufferCount];
        var buffers = new IntPtr[BufferCount];
        var started = DateTime.UtcNow;
        var opened = false;
        try
        {
            var format = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = SampleRate * 2,
                cbSize = 0,
            };
            var result = waveInOpenEvent(out handle, deviceIndex, ref format, _event!.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CALLBACK_EVENT);
            if (result != MMSYSERR_NOERROR)
            {
                handle = IntPtr.Zero;
                throw new AudioRecorderException(OpenErrorMessage(result));
            }

            for (var i = 0; i < BufferCount; i++)
            {
                buffers[i] = Marshal.AllocHGlobal(BytesPerBuffer);
                headers[i] = Marshal.AllocHGlobal(HeaderSize);
                Marshal.StructureToPtr(new WAVEHDR { lpData = buffers[i], dwBufferLength = BytesPerBuffer }, headers[i], false);
                Check(waveInPrepareHeader(handle, headers[i], HeaderSize), "prepare buffer");
                Check(waveInAddBuffer(handle, headers[i], HeaderSize), "queue buffer");
            }

            Check(waveInStart(handle), "start");
            opened = true;
            started = DateTime.UtcNow;
            _opened!.TrySetResult(true);

            while (!_stopRequested)
            {
                _event!.WaitOne(200);
                DrainBuffers(handle, headers, requeue: true);
            }

            waveInStop(handle);
            waveInReset(handle); // Marks every queued buffer as done.
            DrainBuffers(handle, headers, requeue: false);
        }
        catch (Exception ex)
        {
            if (!opened)
            {
                _opened?.TrySetException(ex is AudioRecorderException ? ex : new AudioRecorderException("Could not start the microphone: " + ex.Message));
            }
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                waveInReset(handle);
                for (var i = 0; i < BufferCount; i++)
                {
                    if (headers[i] != IntPtr.Zero) waveInUnprepareHeader(handle, headers[i], HeaderSize);
                }

                waveInClose(handle);
            }

            for (var i = 0; i < BufferCount; i++)
            {
                if (headers[i] != IntPtr.Zero) Marshal.FreeHGlobal(headers[i]);
                if (buffers[i] != IntPtr.Zero) Marshal.FreeHGlobal(buffers[i]);
            }

            CompleteCapture(opened);
        }
    }

    /// <summary>Publishes the captured audio and releases per-recording state (capture thread only).</summary>
    private void CompleteCapture(bool opened)
    {
        RecordingResult? recording = null;
        if (opened && !_discard && _captured.Length > 0)
        {
            recording = new RecordingResult(_captured.ToArray(), TimeSpan.FromSeconds(_captured.Length / (2.0 * SampleRate)), !_anyNonZeroSample);
        }

        TaskCompletionSource<RecordingResult?>? finished;
        lock (_lock)
        {
            finished = _finished;
            _thread = null;
            _event?.Dispose();
            _event = null;
            _captured = new MemoryStream();
        }

        finished?.TrySetResult(recording);
    }

    /// <summary>Test mode: feeds <see cref="TestInputPcm"/> in 50 ms chunks, then silence, until stopped.</summary>
    private void TestCaptureLoop(byte[] pcm)
    {
        _opened!.TrySetResult(true);
        var offset = 0;
        while (!_stopRequested)
        {
            _event!.WaitOne(BufferMilliseconds);
            if (_stopRequested || _discard) break;
            var chunk = new byte[BytesPerBuffer];
            var count = Math.Clamp(pcm.Length - offset, 0, BytesPerBuffer);
            Array.Copy(pcm, offset, chunk, 0, count);
            offset += count;
            _captured.Write(chunk, 0, chunk.Length);
            if (!_anyNonZeroSample && chunk.Any(b => b != 0)) _anyNonZeroSample = true;
            LevelAvailable?.Invoke(WavEncoder.Rms(chunk));
            SamplesAvailable?.Invoke(chunk);
        }

        CompleteCapture(opened: true);
    }

    private void DrainBuffers(IntPtr handle, IntPtr[] headers, bool requeue)
    {
        for (var i = 0; i < headers.Length; i++)
        {
            var header = Marshal.PtrToStructure<WAVEHDR>(headers[i]);
            if ((header.dwFlags & WHDR_DONE) == 0) continue;
            var recorded = (int)header.dwBytesRecorded;
            if (recorded > 0)
            {
                var chunk = new byte[recorded];
                Marshal.Copy(header.lpData, chunk, 0, recorded);
                if (!_discard)
                {
                    _captured.Write(chunk, 0, recorded);
                    if (!_anyNonZeroSample && chunk.Any(b => b != 0)) _anyNonZeroSample = true;
                    try
                    {
                        LevelAvailable?.Invoke(WavEncoder.Rms(chunk));
                        SamplesAvailable?.Invoke(chunk);
                    }
                    catch (Exception)
                    {
                        // Listener failures must not stop audio capture.
                    }
                }
            }

            if (requeue && !_stopRequested)
            {
                header.dwBytesRecorded = 0;
                header.dwFlags &= ~WHDR_DONE;
                Marshal.StructureToPtr(header, headers[i], false);
                waveInAddBuffer(handle, headers[i], HeaderSize);
            }
        }
    }

    private static void Check(int result, string step)
    {
        if (result != MMSYSERR_NOERROR) throw new AudioRecorderException($"Microphone failed to {step} (error {result}).");
    }

    private static string OpenErrorMessage(int result) => result switch
    {
        MMSYSERR_ALLOCATED => "The microphone is in use or access is blocked. Check Windows Settings › Privacy › Microphone and allow desktop apps.",
        MMSYSERR_BADDEVICEID or MMSYSERR_NODRIVER => "No microphone was found. Connect a microphone or choose another one in Settings.",
        _ => $"Could not open the microphone (error {result}). Check Windows Settings › Privacy › Microphone.",
    };
}
