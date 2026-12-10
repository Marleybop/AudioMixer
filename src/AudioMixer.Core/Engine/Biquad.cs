using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>Normalised biquad coefficients (a0 = 1).</summary>
public readonly record struct BiquadCoefficients(double B0, double B1, double B2, double A1, double A2)
{
    public static readonly BiquadCoefficients Identity = new(1, 0, 0, 0, 0);

    public bool IsIdentity => this == Identity;

    /// <summary>
    /// Coefficients for one EQ band, from Robert Bristow-Johnson's "Audio EQ Cookbook". <paramref name="q"/> is the
    /// filter's Q (shelves use it as Q too, not as a slope). Gain only affects peaking and shelving filters.
    /// </summary>
    public static BiquadCoefficients For(FilterType type, double frequency, double q, double gainDb, double sampleRate)
    {
        if (type == FilterType.Bypass || frequency <= 0 || q <= 0)
            return Identity;
        var f = Math.Min(frequency, sampleRate * 0.49); // keep below Nyquist
        var w0 = 2 * Math.PI * f / sampleRate;
        var cos = Math.Cos(w0);
        var sin = Math.Sin(w0);
        var alpha = sin / (2 * q);
        var a = Math.Pow(10, gainDb / 40);

        double b0, b1, b2, a0, a1, a2;
        switch (type)
        {
            case FilterType.LowPass:
                b0 = (1 - cos) / 2; b1 = 1 - cos; b2 = (1 - cos) / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case FilterType.HighPass:
                b0 = (1 + cos) / 2; b1 = -(1 + cos); b2 = (1 + cos) / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case FilterType.BandPass: // constant skirt gain, peak gain = Q
                b0 = sin / 2; b1 = 0; b2 = -sin / 2;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case FilterType.BandPass0dB: // constant 0 dB peak gain
                b0 = alpha; b1 = 0; b2 = -alpha;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case FilterType.Notch:
                b0 = 1; b1 = -2 * cos; b2 = 1;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case FilterType.AllPass:
                b0 = 1 - alpha; b1 = -2 * cos; b2 = 1 + alpha;
                a0 = 1 + alpha; a1 = -2 * cos; a2 = 1 - alpha;
                break;
            case FilterType.Peaking:
                if (gainDb == 0)
                    return Identity;
                b0 = 1 + alpha * a; b1 = -2 * cos; b2 = 1 - alpha * a;
                a0 = 1 + alpha / a; a1 = -2 * cos; a2 = 1 - alpha / a;
                break;
            case FilterType.LowShelf:
            {
                if (gainDb == 0)
                    return Identity;
                var s = 2 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1) - (a - 1) * cos + s);
                b1 = 2 * a * ((a - 1) - (a + 1) * cos);
                b2 = a * ((a + 1) - (a - 1) * cos - s);
                a0 = (a + 1) + (a - 1) * cos + s;
                a1 = -2 * ((a - 1) + (a + 1) * cos);
                a2 = (a + 1) + (a - 1) * cos - s;
                break;
            }
            case FilterType.HighShelf:
            {
                if (gainDb == 0)
                    return Identity;
                var s = 2 * Math.Sqrt(a) * alpha;
                b0 = a * ((a + 1) + (a - 1) * cos + s);
                b1 = -2 * a * ((a - 1) + (a + 1) * cos);
                b2 = a * ((a + 1) + (a - 1) * cos - s);
                a0 = (a + 1) - (a - 1) * cos + s;
                a1 = 2 * ((a - 1) - (a + 1) * cos);
                a2 = (a + 1) - (a - 1) * cos - s;
                break;
            }
            default:
                return Identity;
        }
        return new(b0 / a0, b1 / a0, b2 / a0, a1 / a0, a2 / a0);
    }

    /// <summary>The filter's gain in dB at <paramref name="frequency"/> (for tests and the EQ graph).</summary>
    public double ResponseDb(double frequency, double sampleRate)
    {
        var w = 2 * Math.PI * frequency / sampleRate;
        var z1 = new System.Numerics.Complex(Math.Cos(-w), Math.Sin(-w));
        var z2 = z1 * z1;
        var h = (B0 + B1 * z1 + B2 * z2) / (1 + A1 * z1 + A2 * z2);
        return 20 * Math.Log10(h.Magnitude);
    }
}

/// <summary>
/// One biquad filter over interleaved audio, with its own state for each audio channel (transposed direct form II, in
/// double precision so low-frequency filters stay quiet). Coefficients can be swapped between blocks; the state carries
/// over so a change doesn't click.
/// </summary>
public sealed class Biquad
{
    readonly double[] _z1;
    readonly double[] _z2;

    public BiquadCoefficients Coefficients { get; set; } = BiquadCoefficients.Identity;

    public Biquad(int channels)
    {
        _z1 = new double[channels];
        _z2 = new double[channels];
    }

    public void Process(Span<float> interleaved, int channels)
    {
        var c = Coefficients;
        if (c.IsIdentity)
            return;
        for (var ch = 0; ch < channels; ch++)
        {
            double z1 = _z1[ch], z2 = _z2[ch];
            for (var i = ch; i < interleaved.Length; i += channels)
            {
                double x = interleaved[i];
                var y = c.B0 * x + z1;
                z1 = c.B1 * x - c.A1 * y + z2;
                z2 = c.B2 * x - c.A2 * y;
                interleaved[i] = (float)y;
            }
            // Flush denormals so silence after a loud passage doesn't cost CPU.
            _z1[ch] = Math.Abs(z1) < 1e-25 ? 0 : z1;
            _z2[ch] = Math.Abs(z2) < 1e-25 ? 0 : z2;
        }
    }

    public void Reset()
    {
        Array.Clear(_z1);
        Array.Clear(_z2);
    }
}
