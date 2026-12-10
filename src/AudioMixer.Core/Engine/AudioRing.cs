namespace AudioMixer.Core.Engine;

/// <summary>
/// A single-producer, single-consumer ring of interleaved float samples: the capture thread writes, the output thread
/// reads, neither waits for the other and neither allocates. Counts are in frames (one sample per audio channel).
/// </summary>
public sealed class AudioRing
{
    readonly float[] _buffer;
    readonly int _mask;
    long _written; // samples ever written (only the writer changes it)
    long _read;    // samples ever read (only the reader changes it)

    public AudioRing(int channels, int capacityFrames)
    {
        Channels = channels;
        var size = 1;
        while (size < capacityFrames * channels)
            size <<= 1;
        _buffer = new float[size];
        _mask = size - 1;
    }

    public int Channels { get; }

    public int CapacityFrames => _buffer.Length / Channels;

    /// <summary>Frames waiting to be read.</summary>
    public int AvailableFrames => (int)((Volatile.Read(ref _written) - Volatile.Read(ref _read)) / Channels);

    /// <summary>Writes whole frames; anything that doesn't fit is dropped and counted in <see cref="Overflows"/>.</summary>
    public void Write(ReadOnlySpan<float> interleaved)
    {
        var written = _written;
        var free = _buffer.Length - (int)(written - Volatile.Read(ref _read));
        var count = Math.Min(interleaved.Length, free);
        count -= count % Channels;
        if (count < interleaved.Length)
            Interlocked.Increment(ref _overflows);
        var start = (int)(written & _mask);
        var first = Math.Min(count, _buffer.Length - start);
        interleaved[..first].CopyTo(_buffer.AsSpan(start));
        interleaved[first..count].CopyTo(_buffer);
        Volatile.Write(ref _written, written + count);
    }

    /// <summary>Copies up to <paramref name="frames"/> frames from the read position onwards without consuming them.</summary>
    public int Peek(Span<float> destination, int offsetFrames, int frames)
    {
        var available = AvailableFrames - offsetFrames;
        frames = Math.Clamp(Math.Min(frames, available), 0, destination.Length / Channels);
        var count = frames * Channels;
        var start = (int)((_read + (long)offsetFrames * Channels) & _mask);
        var first = Math.Min(count, _buffer.Length - start);
        _buffer.AsSpan(start, first).CopyTo(destination);
        _buffer.AsSpan(0, count - first).CopyTo(destination[first..]);
        return frames;
    }

    /// <summary>Consumes frames without copying them.</summary>
    public void Skip(int frames)
    {
        frames = Math.Clamp(frames, 0, AvailableFrames);
        Volatile.Write(ref _read, _read + (long)frames * Channels);
    }

    long _overflows;

    /// <summary>How often a write didn't fit (the reader fell behind).</summary>
    public long Overflows => Interlocked.Read(ref _overflows);
}
