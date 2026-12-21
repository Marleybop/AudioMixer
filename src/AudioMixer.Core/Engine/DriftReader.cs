namespace AudioMixer.Core.Engine;

/// <summary>
/// Reads a capture ring at the output's pace. Two sound cards never run at exactly the same rate, so the ring slowly
/// fills or drains; this reader keeps it near <see cref="TargetFrames"/> by resampling very slightly faster or slower
/// (cubic interpolation, at most ±0.2 %, which nobody can hear). It also handles the gaps an idle channel leaves:
/// Windows sends no loopback audio while nothing plays, so an empty ring is silence, not an error. When audio comes
/// back the reader waits until the ring holds the target again, so playback restarts with its full safety margin.
/// </summary>
public sealed class DriftReader
{
    const double MaxCorrection = 0.002;
    const double Gain = 0.005;           // ratio change per unit of relative fill error
    const double IntegralGain = 0.00002; // per read
    const double FillSmoothing = 0.02;   // per read; about half a second of averaging at 10 ms reads

    readonly AudioRing _ring;
    readonly int _channels;
    readonly float[] _prev;
    readonly float[] _scratch;
    double _phase;
    double _smoothedFill;
    double _integral; // kept across gaps: the clocks' difference doesn't change when a channel goes quiet
    bool _playing;

    public DriftReader(AudioRing ring, int targetFrames, int maxFramesPerRead)
    {
        _ring = ring;
        _channels = ring.Channels;
        TargetFrames = targetFrames;
        _prev = new float[_channels];
        _scratch = new float[(maxFramesPerRead * 2 + 8) * _channels];
    }

    /// <summary>How much audio to keep buffered, in frames: the safety margin against capture jitter.</summary>
    public int TargetFrames { get; }

    /// <summary>Drop the backlog if the ring holds more than this beyond the target (after a stall).</summary>
    public int MaxExcessFrames { get; init; } = 2400;

    /// <summary>The current resampling ratio (input frames per output frame); 1 = no correction.</summary>
    public double Ratio { get; private set; } = 1;

    public bool IsPlaying => _playing;

    /// <summary>The averaged buffer level the drift control works from, in frames.</summary>
    public double SmoothedFill => _smoothedFill;

    /// <summary>Times the ring ran dry while playing (a glitch, unless the channel just went quiet).</summary>
    public long Underruns { get; private set; }

    /// <summary>Times a backlog was dropped to get back to the target.</summary>
    public long Resyncs { get; private set; }

    /// <summary>Fills <paramref name="output"/> (interleaved, whole frames). Returns false if it wrote silence.</summary>
    public bool Read(Span<float> output)
    {
        var frames = output.Length / _channels;
        var available = _ring.AvailableFrames;

        if (!_playing)
        {
            if (available < TargetFrames)
            {
                output.Clear();
                return false;
            }
            _playing = true;
            _phase = 0;
            // Start exactly at the target: a burst on start-up would otherwise push the drift control off for seconds.
            _ring.Skip(available - TargetFrames);
            available = TargetFrames;
            _smoothedFill = available;
            Array.Clear(_prev);
        }

        if (available > TargetFrames + MaxExcessFrames)
        {
            _ring.Skip(available - TargetFrames);
            available = TargetFrames;
            _smoothedFill = available;
            Resyncs++;
        }

        _smoothedFill += FillSmoothing * (available - _smoothedFill);
        // Proportional and integral: the integral settles on the clocks' real difference, so the buffer ends up at its
        // target instead of short of it.
        var error = (_smoothedFill - TargetFrames) / TargetFrames;
        _integral = Math.Clamp(_integral + IntegralGain * error, -MaxCorrection, MaxCorrection);
        Ratio = 1 + Math.Clamp(Gain * error + _integral, -MaxCorrection, MaxCorrection);

        var end = _phase + frames * Ratio;
        var needed = (int)Math.Floor(_phase + (frames - 1) * Ratio) + 3;
        if (available < needed)
        {
            // Ran dry: go quiet and wait for the full margin again.
            output.Clear();
            _playing = false;
            Underruns++;
            return false;
        }

        // _scratch = [the frame before the read position] + the frames ahead, so every point has a neighbour on each side.
        var span = _scratch.AsSpan(0, (needed + 1) * _channels);
        _prev.CopyTo(span);
        _ring.Peek(span[_channels..], 0, needed);

        for (var f = 0; f < frames; f++)
        {
            var p = _phase + f * Ratio;
            var i = (int)p;
            var t = (float)(p - i);
            var o = i * _channels;
            for (var ch = 0; ch < _channels; ch++)
            {
                float xm1 = span[o + ch], x0 = span[o + _channels + ch], x1 = span[o + 2 * _channels + ch], x2 = span[o + 3 * _channels + ch];
                output[f * _channels + ch] = Hermite(xm1, x0, x1, x2, t);
            }
        }

        var advance = (int)Math.Floor(end);
        span.Slice(advance * _channels, _channels).CopyTo(_prev);
        _ring.Skip(advance);
        _phase = end - advance;
        return true;
    }

    static float Hermite(float xm1, float x0, float x1, float x2, float t)
    {
        var c1 = 0.5f * (x1 - xm1);
        var c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
        var c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
        return ((c3 * t + c2) * t + c1) * t + x0;
    }
}
