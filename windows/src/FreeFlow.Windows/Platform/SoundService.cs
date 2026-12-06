using System.Media;
using FreeFlow.Core.Audio;

namespace FreeFlow.Windows.Platform;

internal enum AlertSound
{
    Start,
    Stop,
    Error,
}

/// <summary>Short synthesized alert tones (no bundled audio assets). Replaces the macOS system sounds.</summary>
internal sealed class SoundService : IDisposable
{
    private const int Rate = 22050;
    private SoundPlayer? _player;
    private MemoryStream? _stream;

    public void Play(AlertSound sound, double volume)
    {
        volume = Math.Clamp(volume, 0, 1);
        if (volume <= 0) return;
        var wav = sound switch
        {
            AlertSound.Start => Tone([(1320, 0.045), (1760, 0.06)], volume),
            AlertSound.Stop => Tone([(880, 0.05), (660, 0.06)], volume),
            _ => Tone([(220, 0.12), (196, 0.16)], volume),
        };
        try
        {
            _player?.Stop();
            _player?.Dispose();
            _stream?.Dispose();
            _stream = new MemoryStream(wav, writable: false);
            _player = new SoundPlayer(_stream);
            _player.Play(); // Asynchronous; never blocks the UI thread.
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            // Sounds are best-effort.
        }
    }

    private static byte[] Tone((double Frequency, double Seconds)[] segments, double volume)
    {
        var total = segments.Sum(s => (int)(s.Seconds * Rate));
        var pcm = new byte[total * 2];
        var offset = 0;
        foreach (var (frequency, seconds) in segments)
        {
            var count = (int)(seconds * Rate);
            for (var i = 0; i < count; i++)
            {
                var envelope = Math.Min(1.0, Math.Min(i / (Rate * 0.004), (count - i) / (Rate * 0.012)));
                var sample = Math.Sin(2 * Math.PI * frequency * i / Rate) * envelope * volume * 0.35;
                var value = (short)(sample * short.MaxValue);
                pcm[offset++] = (byte)(value & 0xFF);
                pcm[offset++] = (byte)((value >> 8) & 0xFF);
            }
        }

        return WavEncoder.Encode(pcm, Rate);
    }

    public void Dispose()
    {
        _player?.Dispose();
        _stream?.Dispose();
    }
}
