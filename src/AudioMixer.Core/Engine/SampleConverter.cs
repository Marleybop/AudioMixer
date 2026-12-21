using System.Buffers.Binary;
using NAudio.Wave;

namespace AudioMixer.Core.Engine;

/// <summary>Turns the raw bytes a capture delivers into float samples, whatever format the device runs in.</summary>
public static class SampleConverter
{
    /// <summary>True if <see cref="ToFloat"/> can read this format.</summary>
    public static bool Supports(WaveFormat format)
    {
        var encoding = Encoding(format);
        return encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32
            || encoding == WaveFormatEncoding.Pcm && format.BitsPerSample is 16 or 24 or 32;
    }

    /// <summary>Converts <paramref name="data"/> into <paramref name="samples"/>; returns how many samples were written.</summary>
    public static int ToFloat(ReadOnlySpan<byte> data, WaveFormat format, Span<float> samples)
    {
        var bytesPerSample = format.BitsPerSample / 8;
        var count = Math.Min(data.Length / bytesPerSample, samples.Length);
        switch (Encoding(format), format.BitsPerSample)
        {
            case (WaveFormatEncoding.IeeeFloat, 32):
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(data)[..count].CopyTo(samples);
                break;
            case (WaveFormatEncoding.Pcm, 16):
                for (var i = 0; i < count; i++)
                    samples[i] = BinaryPrimitives.ReadInt16LittleEndian(data[(i * 2)..]) / 32768f;
                break;
            case (WaveFormatEncoding.Pcm, 24):
                for (var i = 0; i < count; i++)
                {
                    var b = data.Slice(i * 3, 3);
                    samples[i] = ((b[0] << 8 | b[1] << 16 | b[2] << 24) >> 8) / 8388608f;
                }
                break;
            case (WaveFormatEncoding.Pcm, 32):
                for (var i = 0; i < count; i++)
                    samples[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(i * 4)..]) / 2147483648f;
                break;
            default:
                throw new NotSupportedException($"Can't read {format}.");
        }
        return count;
    }

    static WaveFormatEncoding Encoding(WaveFormat format) =>
        format is WaveFormatExtensible extensible ? extensible.ToStandardWaveFormat().Encoding : format.Encoding;
}
