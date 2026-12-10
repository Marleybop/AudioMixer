using System.Diagnostics;
using AudioMixer.Core.Audio;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.Wave;

/// <summary>
/// latency [channel] — how long AudioMixer's engine takes to get a channel to the headset. Turns Sonar's routing off
/// for the channel (Media if none given), runs the engine on it, plays short clicks into the channel and times each one
/// from the channel's own capture to the headset's output (both loopback, by their capture timestamps). Sonar's routing
/// is put back afterwards. Plays about 6 s of quiet clicks.
/// </summary>
static class LatencyCommand
{
    public static async Task Run(AudioEndpoints endpoints, string[] args)
    {
        var channel = args.Skip(1).Select(a => !int.TryParse(a, out _) && Enum.TryParse<Channel>(a, true, out var c) ? c : (Channel?)null)
            .OfType<Channel>().FirstOrDefault(Channel.Media);
        var all = endpoints.GetAll();
        var source = all.FirstOrDefault(e => e.SonarChannel == channel && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        var headset = all.FirstOrDefault(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        using var sonar = SonarEngine.TryCreate(out var error);
        if (source is null || headset is null || sonar is null)
        {
            Console.WriteLine($"Needs the {channel} channel's Sonar device and the headset active, and Sonar's engine. {error}");
            return;
        }

        var previous = sonar.GetOutputDevice(channel);
        using var enumerator = new MMDeviceEnumerator();
        using var sourceDevice = enumerator.GetDevice(source.Id);
        using var headsetDevice = enumerator.GetDevice(headset.Id);
        try
        {
            sonar.SetOutputDevice(channel, null);
            using var engine = new AudioEngine();
            engine.Apply([new ChannelRoute(channel, source.Id, headset.Id)]);
            using var atSource = new ClickWatch(sourceDevice);
            using var atHeadset = new SignalRecorder(headsetDevice);
            await Task.Delay(500);

            using var clicks = new WasapiPlayerBuilder().WithDevice(sourceDevice).WithSharedMode().Build();
            clicks.Init(new ClickTrain(48000).ToWaveProvider());
            clicks.Play();
            for (var second = 0; second < 6; second++)
            {
                await Task.Delay(1000);
                if (args.Contains("--debug"))
                    foreach (var s in engine.Stats())
                        Console.WriteLine($"  {second}s: playing {s.Playing}, peak {s.Peak:0.000}, buffered {s.BufferedFrames:0}, sonar routing {(string.IsNullOrEmpty(sonar.GetOutputDevice(channel)) ? "off" : "ON")}");
            }
            clicks.Stop();
            await Task.Delay(300);

            var sent = atSource.Clicks();
            var arrived = new List<double>();
            if (args.Contains("--debug"))
            {
                Console.WriteLine("sent:    " + string.Join(" ", sent.Take(8).Select(t => (t % 1000).ToString("0.000"))));
                foreach (var s in engine.Stats())
                    Console.WriteLine($"  playing {s.Playing}, peak {s.Peak:0.000}");
            }
            var delays = sent.Select(t => atHeadset.FindClick(t, t + 0.25) is { } a ? (a - t) * 1000 : double.NaN)
                .Where(d => !double.IsNaN(d)).OrderBy(d => d).ToList();
            if (delays.Count == 0)
            {
                Console.WriteLine($"No clicks made it through ({sent.Count} sent).");
                return;
            }
            Console.WriteLine($"{channel} → headset through AudioMixer's engine: median {delays[delays.Count / 2]:0.0} ms, " +
                $"p95 {delays[(int)(delays.Count * 0.95)]:0.0} ms, min {delays[0]:0.0} ms, max {delays[^1]:0.0} ms ({delays.Count} of {sent.Count} clicks)");
            foreach (var line in engine.Describe())
                Console.WriteLine("  " + line);
            foreach (var s in engine.Stats())
                Console.WriteLine($"  underruns {s.Underruns}, overflows {s.Overflows}, resyncs {s.Resyncs}");
        }
        finally
        {
            sonar.SetOutputDevice(channel, string.IsNullOrEmpty(previous) ? null : previous);
            Console.WriteLine("Sonar's routing put back.");
        }
    }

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

    /// <summary>Loopback-captures a device and keeps its first channel, so clicks can be found by their shape (game audio and
    /// all), not by level.</summary>
    sealed class SignalRecorder : IDisposable
    {
        readonly WasapiRecorder _recorder;
        readonly List<float> _samples = [];
        readonly float[] _buffer = new float[96000 * 8];
        readonly int _rate;
        double _start = double.NaN;

        public SignalRecorder(MMDevice device)
        {
            _recorder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithLoopbackCapture().Build();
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
}
