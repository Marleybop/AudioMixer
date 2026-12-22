using System.Diagnostics;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Reads one channel's capture ring at the output's pace and keeps the two clocks in step.
/// <para>
/// Capture arrives in packets (10 ms for loopback) on one clock; the output reads blocks on another, and their wake-ups
/// slowly slide past each other. The ring's level at the moment of a read therefore jumps by up to a packet depending on
/// which side woke first. Controlling that raw level makes the drift control chase the timing instead of the clocks (the
/// cause of the old engine's crackling). So the level is first corrected to what it would be if audio arrived
/// continuously, using when the last packet came in (<see cref="AudioRing.LastWriteTimestamp"/>), and that steady value
/// is what the controller holds at its target.
/// </para>
/// <para>
/// The target is the least buffering that the timing allows: one read, half a packet, and a safety margin. The margin
/// starts small, grows when the ring runs dry and shrinks again after long clean stretches. Running dry or dropping a
/// backlog never cuts the sound hard: it fades out and back in. A channel whose apps stop playing (loopback then sends
/// nothing) fades out too, but that's silence, not a fault, and isn't counted.
/// </para>
/// </summary>
public sealed class DriftReader
{
    /// <summary>Most the read speed is ever bent from the input's: 0.1 %, far beyond real clocks and inaudible.</summary>
    const double MaxCorrection = 0.001;
    // The drift control, in real time so it behaves the same at any read size. Buffer error e (seconds of audio above
    // the target) changes at -(ratio - 1), so with ratio - 1 = Kp·e + Ki·∫e the loop is s² + Kp·s + Ki: Kp = 0.1/s and
    // Ki = 0.0025/s² give a natural period of about 2 minutes and damping 1 (no ringing), far slower than the level
    // averaging below, and 1 ms of error corrects at 100 ppm. Real clock offsets (≤ a few hundred ppm) settle in minutes.
    const double Kp = 0.1;
    const double Ki = 0.0025;
    /// <summary>Time constant of the corrected level's averaging, in seconds.</summary>
    const double LevelSeconds = 0.5;
    /// <summary>A stop the next packet ends within this long was a late packet; longer is the apps pausing.</summary>
    const double LateLimitSeconds = 0.05;

    readonly AudioRing _ring;
    readonly int _channels;
    readonly int _sampleRate;
    readonly int _fadeOutFrames;
    readonly int _fadeInFrames;
    readonly int _minMarginFrames;
    readonly int _maxMarginFrames;
    readonly int _marginStepFrames;
    readonly int _maxPacketFrames;
    readonly long _cleanReadsBeforeShrink;
    readonly float[] _prev;
    readonly float[] _last;
    readonly float[] _scratch;
    double _phase;
    double _integral; // kept across gaps: the clocks' difference doesn't change when a channel goes quiet
    double _level;
    bool _playing;
    bool _levelValid;
    int _fadeInLeft;
    int _declickLeft;
    readonly float[] _declickOffset;
    long _cleanReads;
    int _worstLateFrames;      // the latest any packet came in this clean stretch, beyond its period
    bool _stopPending;         // ran dry; not yet known whether a packet was late or the apps went quiet
    long _stopLastWrite;       // the last packet's time when it ran dry
    int _stopLeftover;         // frames left in the ring then: the end of the old sound if the apps paused

    /// <param name="ring">The channel's capture ring.</param>
    /// <param name="sampleRate">The output's rate, which the ring is filled at.</param>
    /// <param name="maxFramesPerRead">The largest block the output asks for.</param>
    public DriftReader(AudioRing ring, int sampleRate, int maxFramesPerRead)
    {
        _ring = ring;
        _channels = ring.Channels;
        _sampleRate = sampleRate;
        _fadeOutFrames = Math.Max(1, sampleRate / 500); // 2 ms
        _fadeInFrames = Math.Max(1, sampleRate / 200);  // 5 ms
        _minMarginFrames = sampleRate / 200;            // 5 ms
        _maxMarginFrames = sampleRate * 40 / 1000;      // 40 ms
        _maxPacketFrames = sampleRate / 50;             // 20 ms: larger writes are bursts, not the packet size
        _marginStepFrames = sampleRate / 200;           // 5 ms
        _cleanReadsBeforeShrink = 60_000;              // about 10 minutes at 10 ms reads
        MarginFrames = _minMarginFrames;
        _prev = new float[_channels];
        _last = new float[_channels];
        _declickOffset = new float[_channels];
        _scratch = new float[(maxFramesPerRead * 2 + 8) * _channels];
    }

    /// <summary>The safety margin on top of what the timing needs, in frames. Grows after a dry ring, shrinks when clean.</summary>
    public int MarginFrames { get; private set; }

    /// <summary>The current resampling ratio (input frames per output frame); 1 = no correction.</summary>
    public double Ratio { get; private set; } = 1;

    public bool IsPlaying => _playing;

    /// <summary>The steady buffer level the drift control works from, in frames (the channel's added latency).</summary>
    public double SmoothedFill => _level;

    /// <summary>Times the ring ran dry because a packet came late: a real glitch (faded, but audible). Counted when the late
    /// packet arrives.</summary>
    public long Underruns { get; private set; }

    /// <summary>Times the channel went quiet because its apps stopped playing (not a fault).</summary>
    public long IdleStops { get; private set; }

    /// <summary>Times a backlog was dropped to get back to the target (after a stall on the output side).</summary>
    public long Resyncs { get; private set; }

    /// <summary>Fills <paramref name="output"/> (interleaved, whole frames). Returns false if it wrote only silence.</summary>
    public bool Read(Span<float> output) => Read(output, Stopwatch.GetTimestamp());

    /// <summary>As <see cref="Read(Span{float})"/>, at a given <see cref="Stopwatch"/> time (for tests).</summary>
    public bool Read(Span<float> output, long now)
    {
        var frames = output.Length / _channels;
        if (_stopPending)
            ClassifyStop(now);
        WatchLateness();
        var available = _ring.AvailableFrames;
        var packet = Math.Clamp(_ring.LastWriteFrames, 1, _maxPacketFrames);
        var target = TargetFrames(frames, packet);

        if (!_playing)
        {
            // Start once a full target is buffered, at exactly the target, so the drift control starts settled.
            var steady = SteadyLevel(available, packet, now);
            if (steady < target || available < frames + 3)
            {
                output.Clear();
                return false;
            }
            var excess = (int)(steady - target);
            if (excess > 0)
                _ring.Skip(excess);
            available = _ring.AvailableFrames;
            _playing = true;
            _phase = 0;
            _levelValid = false;
            _fadeInLeft = _fadeInFrames;
            Array.Clear(_prev);
        }

        var level = SteadyLevel(available, packet, now);
        if (level > target + _sampleRate / 20) // more than 50 ms beyond the target: the output stalled; catch up
        {
            _ring.Skip((int)(level - target));
            available = _ring.AvailableFrames;
            level = SteadyLevel(available, packet, now);
            _levelValid = false;
            _declickLeft = -1; // set up after this block is read, from the jump it makes
            _ring.Peek(_prev, 0, 1); // the new position's own first frame as its left neighbour
            Resyncs++;
        }
        if (!_levelValid)
        {
            _level = level;
            _levelValid = true;
        }
        else
            _level += Math.Min(1, frames / (_sampleRate * LevelSeconds)) * (level - _level);

        UpdateRatio(target, frames / (double)_sampleRate);

        var needed = (int)Math.Floor(_phase + (frames - 1) * Ratio) + 3;
        if (available < needed)
        {
            Stop(output, now);
            return true; // the fade-out tail is real audio
        }

        Resample(output, frames, needed);
        if (_fadeInLeft > 0)
            FadeIn(output, frames);
        if (_declickLeft != 0)
            Declick(output, frames);
        output[^_channels..].CopyTo(_last);

        // After a long clean stretch, give back 1 ms of margin, but only if no packet in that stretch came close to using it.
        if (++_cleanReads >= _cleanReadsBeforeShrink)
        {
            var smaller = MarginFrames - _sampleRate / 1000;
            if (smaller >= _minMarginFrames && smaller >= _worstLateFrames + _marginStepFrames)
                MarginFrames = smaller;
            _cleanReads = 0;
            _worstLateFrames = 0;
        }
        return true;
    }

    /// <summary>Frames to keep buffered on average: one read, half a packet (the level swings ± half a packet around its
    /// average as packets come and go) and the margin.</summary>
    int TargetFrames(int readFrames, int packetFrames) => readFrames + 3 + packetFrames / 2 + MarginFrames;

    /// <summary>
    /// The ring's level as if audio arrived continuously: right after a packet the ring holds about half a packet more
    /// than average, just before the next one about half a packet less.
    /// </summary>
    double SteadyLevel(int available, int packetFrames, long now)
    {
        var since = (now - _ring.LastWriteTimestamp) / (double)Stopwatch.Frequency;
        var period = packetFrames / (double)_sampleRate;
        var x = Math.Clamp(since / period, 0, 1);
        return available - packetFrames * (0.5 - x);
    }

    void UpdateRatio(int target, double dt)
    {
        var error = (_level - target) / _sampleRate; // seconds of audio above the target
        var p = Kp * error;
        var next = Math.Clamp(_integral + Ki * error * dt, -MaxCorrection, MaxCorrection);
        // Anti-windup: hold the integral while the output is pinned at its limit and the error pushes further that way.
        var pinned = Math.Abs(p + next) >= MaxCorrection && Math.Sign(error) == Math.Sign(p + next);
        if (!pinned)
            _integral = next;
        Ratio = 1 + Math.Clamp(p + _integral, -MaxCorrection, MaxCorrection);
    }

    /// <summary>Ran dry: fade from the last sample to silence and wait for the margin again.</summary>
    void Stop(Span<float> output, long now)
    {
        var frames = output.Length / _channels;
        output.Clear();
        var tail = Math.Min(frames, _fadeOutFrames);
        for (var f = 0; f < tail; f++)
        {
            var g = 1 - (f + 1) / (float)tail;
            for (var ch = 0; ch < _channels; ch++)
                output[f * _channels + ch] = _last[ch] * g;
        }
        Array.Clear(_last);
        _playing = false;
        _stopPending = true;
        _stopLastWrite = _ring.LastWriteTimestamp;
        _stopLeftover = _ring.AvailableFrames;
    }

    /// <summary>Keeps the latest any packet came in this clean stretch, to know how much of the margin is really used.</summary>
    void WatchLateness() => _worstLateFrames = Math.Max(_worstLateFrames, _ring.TakeWorstLateFrames());

    /// <summary>
    /// Decides what the last stop was, once the next packet comes (or doesn't). A packet within 50 ms means it was late:
    /// an underrun, so the margin grows by at least how late it was. None means the apps stopped playing.
    /// </summary>
    void ClassifyStop(long now)
    {
        var last = _ring.LastWriteTimestamp;
        if (last != _stopLastWrite)
        {
            var gap = (last - _stopLastWrite) / (double)Stopwatch.Frequency;
            if (gap <= LateLimitSeconds)
            {
                Underruns++;
                var period = Math.Clamp(_ring.LastWriteFrames, 1, _maxPacketFrames) / (double)_sampleRate;
                var lateFrames = (int)((gap - period) * _sampleRate);
                MarginFrames = Math.Clamp(Math.Max(MarginFrames + _marginStepFrames, lateFrames + _marginStepFrames),
                    _minMarginFrames, _maxMarginFrames);
                _cleanReads = 0;
            }
            else
                Paused();
            _stopPending = false;
        }
        else if ((now - _stopLastWrite) / (double)Stopwatch.Frequency > LateLimitSeconds)
        {
            Paused();
            _stopPending = false;
        }
    }

    /// <summary>The apps paused: drop what was left of the old sound, so it isn't spliced onto the next one.</summary>
    void Paused()
    {
        IdleStops++;
        _ring.Skip(Math.Min(_stopLeftover, _ring.AvailableFrames));
    }

    void Resample(Span<float> output, int frames, int needed)
    {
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

        var end = _phase + frames * Ratio;
        var advance = (int)Math.Floor(end);
        span.Slice(advance * _channels, _channels).CopyTo(_prev);
        _ring.Skip(advance);
        _phase = end - advance;
    }

    void FadeIn(Span<float> output, int frames)
    {
        var done = _fadeInFrames - _fadeInLeft;
        var count = Math.Min(frames, _fadeInLeft);
        for (var f = 0; f < count; f++)
        {
            var g = (done + f + 1) / (float)_fadeInFrames;
            for (var ch = 0; ch < _channels; ch++)
                output[f * _channels + ch] *= g;
        }
        _fadeInLeft -= count;
    }

    /// <summary>
    /// After a jump in the read position, bends the start of the new audio from where the old audio left off, over 2 ms,
    /// so the jump makes no step (a click). Cheaper and gentler than fading out and back in.
    /// </summary>
    void Declick(Span<float> output, int frames)
    {
        if (_declickLeft < 0)
        {
            for (var ch = 0; ch < _channels; ch++)
                _declickOffset[ch] = _last[ch] - output[ch];
            _declickLeft = _fadeOutFrames;
        }
        var done = _fadeOutFrames - _declickLeft;
        var count = Math.Min(frames, _declickLeft);
        for (var f = 0; f < count; f++)
        {
            var g = 1 - (done + f) / (float)Math.Max(1, _fadeOutFrames - 1); // 1 on the first frame, exactly 0 on the last
            for (var ch = 0; ch < _channels; ch++)
                output[f * _channels + ch] += _declickOffset[ch] * g;
        }
        _declickLeft -= count;
    }

    static float Hermite(float xm1, float x0, float x1, float x2, float t)
    {
        var c1 = 0.5f * (x1 - xm1);
        var c2 = xm1 - 2.5f * x0 + 2f * x1 - 0.5f * x2;
        var c3 = 0.5f * (x2 - xm1) + 1.5f * (x0 - x1);
        return ((c3 * t + c2) * t + c1) * t + x0;
    }
}
