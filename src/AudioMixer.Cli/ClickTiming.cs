using AudioMixer.Core.Engine;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// Click timing shared by the latency and cable-check commands: a click train to play, a watcher that notes when each
// click leaves (by loopback), and a recorder that finds each click where it arrives (by matched filter).

/// <summary>A 5 ms 2 kHz click at −20 dBFS every 250 ms.</summary>
sealed class ClickTrain(int rate) : ISampleProvider
{
    long _frame;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);

    public int Read(Span<float> buffer)
    {
        for (var i = 0; i < buffer.Length; i += 2, _frame++)
        {
            var inPeriod = _frame % (rate / 4);
            buffer[i] = buffer[i + 1] = inPeriod < rate / 200 ? 0.1f * MathF.Sin(2 * MathF.PI * 2000 * inPeriod / rate) : 0;
        }
        return buffer.Length;
    }
}

/// <summary>Captures a device (loopback by default) and keeps its first channel, so clicks can be found by their shape (game audio and
/// all), not by level.</summary>
sealed class SignalRecorder : IDisposable
{
    readonly WasapiRecorder _recorder;
    readonly List<float> _samples = [];
    readonly float[] _buffer = new float[96000 * 8];
    readonly int _rate;
    double _start = double.NaN;

    public SignalRecorder(MMDevice device, bool loopback = true)
    {
        var builder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode();
        _recorder = (loopback ? builder.WithLoopbackCapture() : builder).Build();
        var format = _recorder.WaveFormat;
        _rate = format.SampleRate;
        _recorder.DataAvailable += (data, _, _, qpc) =>
        {
            var n = SampleConverter.ToFloat(data, format, _buffer);
            lock (_samples)
            {
                if (double.IsNaN(_start))
                    _start = qpc / 1e7;
                for (var i = 0; i < n; i += format.Channels)
                    _samples.Add(_buffer[i]);
            }
        };
        _recorder.StartRecording();
    }

    /// <summary>Start time of the click (a 2 kHz burst, 5 ms) between two times, by matched filter; null if not found.</summary>
    public double? FindClick(double from, double to)
    {
        lock (_samples)
        {
            var a = (int)((from - _start) * _rate);
            var b = Math.Min((int)((to - _start) * _rate), _samples.Count - _rate / 200);
            if (a < 0 || b <= a)
                return null;
            var length = _rate / 200;
            double best = 0;
            var bestAt = -1;
            for (var s = a; s < b; s++)
            {
                double dot = 0, energy = 0;
                for (var k = 0; k < length; k++)
                {
                    var x = _samples[s + k];
                    dot += x * Math.Sin(2 * Math.PI * 2000 * k / _rate);
                    energy += x * x;
                }
                // Normalised correlation: high only where the signal looks like the click.
                var score = dot / Math.Sqrt(energy * length / 2 + 1e-12);
                if (score > best)
                {
                    best = score;
                    bestAt = s;
                }
            }
            return best > 0.8 && bestAt >= 0 ? _start + bestAt / (double)_rate : null;
        }
    }

    public void Dispose()
    {
        _recorder.StopRecording();
        _recorder.Dispose();
    }
}

/// <summary>Loopback-captures a device and notes when each click starts, in seconds of QPC time.</summary>
sealed class ClickWatch : IDisposable
{
    readonly WasapiRecorder _recorder;
    readonly List<double> _clicks = [];
    readonly float[] _samples = new float[96000 * 8];
    double _lastClick = double.NegativeInfinity;

    public ClickWatch(MMDevice device)
    {
        _recorder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithLoopbackCapture().Build();
        var format = _recorder.WaveFormat;
        _recorder.DataAvailable += (data, _, _, qpc) =>
        {
            var n = SampleConverter.ToFloat(data, format, _samples);
            var start = qpc / 1e7; // QPC position is in 100 ns units
            for (var i = 0; i < n; i += format.Channels)
            {
                if (Math.Abs(_samples[i]) < 0.05f)
                    continue;
                var t = start + i / format.Channels / (double)format.SampleRate;
                if (t - _lastClick > 0.1)
                    lock (_clicks)
                        _clicks.Add(t);
                _lastClick = t;
            }
        };
        _recorder.StartRecording();
    }

    public List<double> Clicks()
    {
        lock (_clicks)
            return [.. _clicks];
    }

    public void Dispose()
    {
        _recorder.StopRecording();
        _recorder.Dispose();
    }
}
