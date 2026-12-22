using System.Diagnostics;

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

    /// <param name="sampleRate">The rate the ring is filled at, to judge how late each write comes.</param>
    public AudioRing(int channels, int capacityFrames, int sampleRate = 48000)
    {
        Channels = channels;
        _ticksPerFrame = Stopwatch.Frequency / (double)sampleRate;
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

    /// <summary>When the last write came in (<see cref="Stopwatch"/> ticks); the reader uses it to see past packet timing.</summary>
    public long LastWriteTimestamp => Volatile.Read(ref _lastWriteTimestamp);

    /// <summary>Frames in the last write (the capture's packet size).</summary>
    public int LastWriteFrames => Volatile.Read(ref _lastWriteFrames);

    /// <summary>Writes whole frames; anything that doesn't fit is dropped and counted in <see cref="Overflows"/>.</summary>
    public void Write(ReadOnlySpan<float> interleaved) => Write(interleaved, Stopwatch.GetTimestamp());

    /// <summary>As <see cref="Write(ReadOnlySpan{float})"/>, stamped with a given time (for tests).</summary>
    public void Write(ReadOnlySpan<float> interleaved, long timestamp)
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
        // Stamp first, then publish the audio: a reader that sees the new audio always sees its time too, so it can only
        // ever think the ring is a little emptier than it is (it reads the level first), never fuller.
        var previous = _lastWriteTimestamp;
        Volatile.Write(ref _lastWriteFrames, count / Channels);
        Volatile.Write(ref _lastWriteTimestamp, timestamp);
        Volatile.Write(ref _written, written + count);
        if (previous != 0)
            NoteLateness(timestamp - previous, interleaved.Length / Channels);
    }

    /// <summary>
    /// How late this write came: the time since the previous write, beyond the length of audio it brings. On-time packets
    /// score 0, a packet held up 25 ms scores 25 ms, the burst right behind it scores below 0. Gaps over 50 ms are the
    /// apps pausing, not lateness.
    /// </summary>
    void NoteLateness(long intervalTicks, int frames)
    {
        if (intervalTicks > Stopwatch.Frequency / 20) // over 50 ms: more than any margin could hide; the apps paused
            return;
        var late = (int)((intervalTicks - frames * _ticksPerFrame) / _ticksPerFrame);
        int current;
        while (late > (current = Volatile.Read(ref _worstLateFrames)))
            if (Interlocked.CompareExchange(ref _worstLateFrames, late, current) == current)
                break;
    }

    /// <summary>The latest any write came since the last call, in frames beyond its own length (0 if none were late).</summary>
    public int TakeWorstLateFrames() => Interlocked.Exchange(ref _worstLateFrames, 0);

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
    long _lastWriteTimestamp;
    int _lastWriteFrames;
    int _worstLateFrames;
    readonly double _ticksPerFrame;

    /// <summary>How often a write didn't fit (the reader fell behind).</summary>
    public long Overflows => Interlocked.Read(ref _overflows);
}
