using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Smart volume: evens out a channel's loudness so quiet scenes come up and loud ones come down. It measures loudness the
/// way broadcast meters do (ITU-R BS.1770 K-weighting, over about 400 ms) and slowly rides a gain towards a target:
/// Loud −14, Balanced −18, Quiet −23 LUFS. It turns down fast (half a second) and up slowly (three seconds) so it doesn't
/// pump, never boosts silence, and corrects at most ±12 dB scaled by <see cref="Amount"/>. The bus limiter catches peaks.
/// </summary>
public sealed class SmartVolumeProcessor
{
    const float MaxCorrectionDb = 12;
    const float SilenceLufs = -50;
    const int Step = 64; // frames between gain updates

    readonly int _channels;
    readonly Biquad _shelf;
    readonly Biquad _highPass;
    readonly float _powerSmoothing;
    readonly float _down;
    readonly float _up;
    float[] _weighted = [];
    double _meanSquare;
    float _gainDb;

    public SmartVolumeProcessor(double sampleRate, int channels)
    {
        _channels = channels;
        // BS.1770's K-weighting: a +4 dB shelf above about 1.7 kHz (the head) and a high-pass at 38 Hz.
        _shelf = new Biquad(channels) { Coefficients = BiquadCoefficients.For(FilterType.HighShelf, 1681.97, 0.7072, 3.9998, sampleRate) };
        _highPass = new Biquad(channels) { Coefficients = BiquadCoefficients.For(FilterType.HighPass, 38.135, 0.5003, 0, sampleRate) };
        _powerSmoothing = Level.Coefficient(400, sampleRate);
        _down = Level.Coefficient(500, sampleRate);
        _up = Level.Coefficient(3000, sampleRate);
    }

    /// <summary>Target loudness in LUFS.</summary>
    public float TargetLufs { get; set; } = -18;

    /// <summary>How much of the correction to apply, 0…1 (Sonar's smart volume level).</summary>
    public float Amount { get; set; } = 1;

    /// <summary>The loudness it measures now, in LUFS (short-term, before its own gain).</summary>
    public float LoudnessLufs => (float)(-0.691 + 10 * Math.Log10(Math.Max(_meanSquare, 1e-12)));

    /// <summary>The gain it applies now, in dB.</summary>
    public float GainDb => _gainDb;

    public static float TargetFor(Loudness loudness) => loudness switch
    {
        Loudness.Loud => -14,
        Loudness.Quiet => -23,
        _ => -18,
    };

    public void Process(Span<float> interleaved)
    {
        if (_weighted.Length < interleaved.Length)
            _weighted = new float[interleaved.Length]; // the block size is fixed, so this happens once
        var weighted = _weighted.AsSpan(0, interleaved.Length);
        interleaved.CopyTo(weighted);
        _shelf.Process(weighted, _channels);
        _highPass.Process(weighted, _channels);

        var amount = Math.Clamp(Amount, 0, 1);
        var frames = interleaved.Length / _channels;
        for (var start = 0; start < frames; start += Step)
        {
            var count = Math.Min(Step, frames - start);
            for (var f = start; f < start + count; f++)
            {
                double power = 0;
                for (var ch = 0; ch < _channels; ch++)
                    power += weighted[f * _channels + ch] * weighted[f * _channels + ch];
                _meanSquare = _powerSmoothing * _meanSquare + (1 - _powerSmoothing) * power;
            }

            // The gain moves slowly, so working it out every few frames (not every sample) is plenty; ramp across the step.
            var from = _gainDb;
            var loudness = LoudnessLufs;
            if (loudness > SilenceLufs)
            {
                var wanted = Math.Clamp(TargetLufs - loudness, -MaxCorrectionDb, MaxCorrectionDb) * amount;
                var coefficient = MathF.Pow(wanted < _gainDb ? _down : _up, count);
                _gainDb = coefficient * _gainDb + (1 - coefficient) * wanted;
            }
            float g0 = Level.FromDb(from), g1 = Level.FromDb(_gainDb);
            for (var f = 0; f < count; f++)
            {
                var gain = g0 + (g1 - g0) * (f + 1) / count;
                for (var ch = 0; ch < _channels; ch++)
                    interleaved[(start + f) * _channels + ch] *= gain;
            }
        }
    }

    public void Reset()
    {
        _shelf.Reset();
        _highPass.Reset();
        _meanSquare = 0;
        _gainDb = 0;
    }
}
