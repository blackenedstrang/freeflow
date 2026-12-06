using System.Buffers.Binary;

namespace FreeFlow.Core.Audio;

/// <summary>Builds a PCM WAV file in memory.</summary>
public static class WavEncoder
{
    public static byte[] Encode(ReadOnlySpan<byte> pcm16, int sampleRate, short channels = 1)
    {
        const short bitsPerSample = 16;
        var blockAlign = (short)(channels * bitsPerSample / 8);
        var byteRate = sampleRate * blockAlign;
        var result = new byte[44 + pcm16.Length];
        var span = result.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + pcm16.Length);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], channels);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], bitsPerSample);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], pcm16.Length);
        pcm16.CopyTo(span[44..]);
        return result;
    }

    /// <summary>Root-mean-square of 16-bit samples, in 0..1.</summary>
    public static float Rms(ReadOnlySpan<byte> pcm16)
    {
        var count = pcm16.Length / 2;
        if (count == 0) return 0;
        double sum = 0;
        for (var i = 0; i < count; i++)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16[(i * 2)..]) / 32768.0;
            sum += sample * sample;
        }

        return (float)Math.Sqrt(sum / count);
    }
}

/// <summary>Streaming linear resampler for mono PCM16 (used for 16 kHz → 24 kHz realtime audio).</summary>
public sealed class Pcm16Resampler
{
    private readonly double _step;
    private double _position;
    private short _previous;
    private bool _hasPrevious;

    public Pcm16Resampler(int sourceRate, int targetRate)
    {
        _step = (double)sourceRate / targetRate;
    }

    public byte[] Process(ReadOnlySpan<byte> pcm16)
    {
        var count = pcm16.Length / 2;
        if (count == 0) return [];
        var input = new short[count + 1];
        var offset = 0;
        if (_hasPrevious)
        {
            input[0] = _previous;
            offset = 1;
        }

        for (var i = 0; i < count; i++) input[offset + i] = BinaryPrimitives.ReadInt16LittleEndian(pcm16[(i * 2)..]);
        var length = count + offset;
        var output = new List<short>((int)(length / _step) + 2);
        while (_position + 1 < length)
        {
            var index = (int)_position;
            var fraction = _position - index;
            output.Add((short)Math.Round(input[index] + ((input[index + 1] - input[index]) * fraction)));
            _position += _step;
        }

        _position -= length - 1;
        _previous = input[length - 1];
        _hasPrevious = true;
        var bytes = new byte[output.Count * 2];
        for (var i = 0; i < output.Count; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), output[i]);
        return bytes;
    }
}

/// <summary>Adaptive meter for the overlay waveform. Port of Sources/LiveAudioLevelNormalizer.swift.</summary>
public sealed class LiveAudioLevelNormalizer
{
    private const float MinimumRms = 0.00001f;
    private const float MinSpanDb = 18;
    private const float PeakHeadroomDb = 8;
    private const float SpeechGateMarginDb = 3;
    private const float MinimumVisibleActiveLevel = 0.12f;
    private const float NoiseGateNormalizedThreshold = 0.06f;
    private const float FloorRiseWindowDb = 4;
    private const float FloorFallBlend = 0.12f;
    private const float FloorRiseBlend = 0.02f;
    private const float PeakAttackBlend = 0.55f;
    private const float PeakReleaseBlend = 0.04f;
    private const float DisplayAttackBlend = 0.45f;
    private const float DisplayReleaseBlend = 0.12f;

    private float _noiseFloorDb = -55;
    private float _peakCeilingDb = -37;
    private float _displayLevel;

    public void Reset()
    {
        _noiseFloorDb = -55;
        _peakCeilingDb = -37;
        _displayLevel = 0;
    }

    public float NormalizedLevel(float rms)
    {
        var levelDb = 20 * MathF.Log10(MathF.Max(rms, MinimumRms));
        var ceilingLimited = MathF.Min(levelDb, _peakCeilingDb - MinSpanDb);
        if (ceilingLimited <= _noiseFloorDb) _noiseFloorDb = Mix(_noiseFloorDb, ceilingLimited, FloorFallBlend);
        else if (ceilingLimited <= _noiseFloorDb + FloorRiseWindowDb) _noiseFloorDb = Mix(_noiseFloorDb, ceilingLimited, FloorRiseBlend);

        var minimumCeiling = _noiseFloorDb + MinSpanDb;
        _peakCeilingDb = levelDb >= _peakCeilingDb
            ? Mix(_peakCeilingDb, levelDb, PeakAttackBlend)
            : Mix(_peakCeilingDb, MathF.Max(levelDb, minimumCeiling), PeakReleaseBlend);
        _peakCeilingDb = MathF.Max(_peakCeilingDb, minimumCeiling);

        var displayCeiling = _peakCeilingDb + PeakHeadroomDb;
        var span = MathF.Max(displayCeiling - _noiseFloorDb, MinSpanDb + PeakHeadroomDb);
        var normalized = Math.Clamp((levelDb - _noiseFloorDb) / span, 0, 1);
        var isActiveSpeech = levelDb >= _noiseFloorDb + SpeechGateMarginDb;
        if (normalized < NoiseGateNormalizedThreshold && levelDb <= _noiseFloorDb + SpeechGateMarginDb) normalized = 0;
        else if (isActiveSpeech) normalized = MathF.Max(normalized, MinimumVisibleActiveLevel);

        _displayLevel = Mix(_displayLevel, normalized, normalized > _displayLevel ? DisplayAttackBlend : DisplayReleaseBlend);
        return _displayLevel;
    }

    private static float Mix(float current, float target, float blend) => current + ((target - current) * blend);
}

/// <summary>
/// Stable ids for capture devices whose (truncated) names can collide. The first device with a
/// name keeps the plain name as its id (compatible with saved settings); later duplicates get "#2", "#3".
/// </summary>
public static class AudioDeviceIds
{
    public static IReadOnlyList<(string Id, string DisplayName)> Assign(IReadOnlyList<string> names)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<(string, string)>(names.Count);
        foreach (var name in names)
        {
            var occurrence = seen[name] = seen.GetValueOrDefault(name) + 1;
            result.Add(occurrence == 1 ? (name, name) : ($"{name}#{occurrence}", $"{name} ({occurrence})"));
        }

        return result;
    }

    /// <summary>Position of the device with this id in the current list, or -1 when it is not connected.</summary>
    public static int IndexOf(IReadOnlyList<string> names, string id)
    {
        var ids = Assign(names);
        for (var i = 0; i < ids.Count; i++)
        {
            if (string.Equals(ids[i].Id, id, StringComparison.Ordinal)) return i;
        }

        return -1;
    }
}

/// <summary>Reads the PCM samples of a simple RIFF/WAVE file.</summary>
public static class WavDecoder
{
    /// <summary>Returns the data chunk of a mono 16-bit PCM WAV at <paramref name="sampleRate"/>, or null for anything else.</summary>
    public static byte[]? ReadPcm16Mono(byte[] wav, int sampleRate)
    {
        if (wav.Length < 12 || System.Text.Encoding.ASCII.GetString(wav, 0, 4) != "RIFF" || System.Text.Encoding.ASCII.GetString(wav, 8, 4) != "WAVE") return null;
        var formatOk = false;
        var offset = 12;
        while (offset + 8 <= wav.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(wav, offset, 4);
            var size = BitConverter.ToInt32(wav, offset + 4);
            var body = offset + 8;
            if (size < 0 || body + (long)size > wav.Length) return null;
            if (id == "fmt " && size >= 16)
            {
                formatOk = BitConverter.ToInt16(wav, body) == 1
                    && BitConverter.ToInt16(wav, body + 2) == 1
                    && BitConverter.ToInt32(wav, body + 4) == sampleRate
                    && BitConverter.ToInt16(wav, body + 14) == 16;
            }
            else if (id == "data")
            {
                return formatOk ? wav.AsSpan(body, size).ToArray() : null;
            }

            offset = body + size + (size & 1);
        }

        return null;
    }
}
