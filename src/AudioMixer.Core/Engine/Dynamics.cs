namespace AudioMixer.Core.Engine;

/// <summary>Helpers shared by the dynamics processors.</summary>
static class Level
{
    public static float ToDb(float linear) => 20 * MathF.Log10(MathF.Max(linear, 1e-9f));

    public static float FromDb(float db) => MathF.Pow(10, db / 20);

    /// <summary>One-pole smoothing coefficient for a time constant, per sample.</summary>
    public static float Coefficient(double milliseconds, double sampleRate) =>
        milliseconds <= 0 ? 0 : (float)Math.Exp(-1000.0 / (milliseconds * sampleRate));
}

/// <summary>
/// A noise gate: closes (turns the signal down by <see cref="RangeDb"/>) while the level stays below the threshold, so
/// keyboard and room noise between words is cut. Opens fast (1 ms), holds 100 ms, then closes over about 60 ms so word endings aren't clipped.
/// With <see cref="Automatic"/>, the threshold follows the background noise level plus <see cref="OffsetDb"/>.
/// All channels are gated together. No allocation.
/// </summary>
public sealed class NoiseGate
{
    readonly float _attack;
    readonly float _release;
    readonly int _holdSamples;
    readonly float _floorRise;
    readonly float _floorFall;
    float _envelope;
    float _gain = 1;
    int _hold;
    float _noiseFloorDb = -70;

    public NoiseGate(double sampleRate)
    {
        _attack = Level.Coefficient(1, sampleRate);
        _release = Level.Coefficient(60, sampleRate);
        _holdSamples = (int)(0.1 * sampleRate);
        // The noise floor drops quickly to quiet moments and rises slowly, so speech doesn't drag it up.
        _floorFall = Level.Coefficient(200, sampleRate);
        _floorRise = Level.Coefficient(5000, sampleRate);
    }

    /// <summary>Gate threshold in dBFS (Sonar's range is −60…−10).</summary>
    public float ThresholdDb { get; set; } = -60;

    /// <summary>How far the closed gate turns the signal down.</summary>
    public float RangeDb { get; set; } = -60;

    /// <summary>Set the threshold from the measured background noise instead of <see cref="ThresholdDb"/>.</summary>
    public bool Automatic { get; set; }

    /// <summary>With <see cref="Automatic"/>: how far above the background noise speech has to be, in dB.</summary>
    public float OffsetDb { get; set; } = 3;

    /// <summary>True while the gate is letting sound through (for a UI light).</summary>
    public bool IsOpen => _gain > 0.5f;

    /// <summary>The background noise level the automatic threshold follows, in dBFS.</summary>
    public float NoiseFloorDb => _noiseFloorDb;

    public void Process(Span<float> interleaved, int channels)
    {
        var closed = Level.FromDb(RangeDb);
        var openRate = 1 - _attack;
        var closeRate = 1 - _release;
        for (var i = 0; i < interleaved.Length; i += channels)
        {
            var peak = 0f;
            for (var ch = 0; ch < channels; ch++)
                peak = MathF.Max(peak, MathF.Abs(interleaved[i + ch]));
            // Peak envelope: jumps up, decays over the release time.
            _envelope = peak > _envelope ? peak : _envelope * _release + peak * closeRate;
            var levelDb = Level.ToDb(_envelope);

            var floorCoefficient = levelDb < _noiseFloorDb ? _floorFall : _floorRise;
            _noiseFloorDb = floorCoefficient * _noiseFloorDb + (1 - floorCoefficient) * levelDb;
            var threshold = Automatic ? _noiseFloorDb + Math.Max(OffsetDb, 1) : ThresholdDb;

            if (levelDb >= threshold)
                _hold = _holdSamples;
            var open = _hold > 0;
            if (_hold > 0)
                _hold--;

            var target = open ? 1f : closed;
            _gain += (target - _gain) * (target > _gain ? openRate : closeRate);
            for (var ch = 0; ch < channels; ch++)
                interleaved[i + ch] *= _gain;
        }
    }

    public void Reset()
    {
        _envelope = 0;
        _gain = 1;
        _hold = 0;
        _noiseFloorDb = -70;
    }
}

/// <summary>
/// A feed-forward compressor with automatic make-up gain (Giannoulis, Massberg and Reiss, "Digital Dynamic Range
/// Compressor Design", JAES 2012: soft knee, log-domain smoothing). Evens out a voice that gets loud and quiet. One
/// <see cref="Amount"/> (0…1) sets threshold, ratio and make-up together, like Sonar's single "compressor" slider.
/// </summary>
public sealed class Compressor
{
    const float KneeDb = 6;

    readonly float _attack;
    readonly float _release;
    float _smoothedReductionDb;
    float _thresholdDb;
    float _ratio;
    float _makeupDb;
    float _amount = -1;

    public Compressor(double sampleRate, double attackMs = 5, double releaseMs = 120)
    {
        _attack = Level.Coefficient(attackMs, sampleRate);
        _release = Level.Coefficient(releaseMs, sampleRate);
        Amount = 0.5f;
    }

    /// <summary>0 = gentle (threshold −20 dB, 2:1), 1 = strong (threshold −40 dB, 8:1).</summary>
    public float Amount
    {
        get => _amount;
        set
        {
            var amount = Math.Clamp(value, 0, 1);
            if (amount == _amount)
                return;
            _amount = amount;
            _thresholdDb = -20 - 20 * amount;
            _ratio = 2 + 6 * amount;
            // Make up half the reduction a full-scale signal would get, so loud speech ends up near where it was.
            _makeupDb = -_thresholdDb * (1 - 1 / _ratio) * 0.5f;
        }
    }

    /// <summary>Gain reduction right now, in dB (positive), for a meter.</summary>
    public float ReductionDb => _smoothedReductionDb;

    public void Process(Span<float> interleaved, int channels)
    {
        for (var i = 0; i < interleaved.Length; i += channels)
        {
            var peak = 0f;
            for (var ch = 0; ch < channels; ch++)
                peak = MathF.Max(peak, MathF.Abs(interleaved[i + ch]));
            var inDb = Level.ToDb(peak);
            var reduction = inDb - StaticCurve(inDb);
            var coefficient = reduction > _smoothedReductionDb ? _attack : _release;
            _smoothedReductionDb = coefficient * _smoothedReductionDb + (1 - coefficient) * reduction;
            var gain = Level.FromDb(_makeupDb - _smoothedReductionDb);
            for (var ch = 0; ch < channels; ch++)
                interleaved[i + ch] *= gain;
        }
    }

    /// <summary>Output level for an input level, in dB (before make-up), with a soft knee.</summary>
    public float StaticCurve(float inDb)
    {
        var over = inDb - _thresholdDb;
        if (2 * over < -KneeDb)
            return inDb;
        if (2 * over > KneeDb)
            return _thresholdDb + over / _ratio;
        var x = over + KneeDb / 2;
        return inDb + (1 / _ratio - 1) * x * x / (2 * KneeDb);
    }

    public float MakeupDb => _makeupDb;

    public void Reset() => _smoothedReductionDb = 0;
}
