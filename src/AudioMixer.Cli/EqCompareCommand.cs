using AudioMixer.Core.Audio;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>
/// eq-compare — plays tones through the Media channel and measures the same EQ as Sonar's APO applies it and as
/// AudioMixer's engine does, each against its own flat setting. Sonar's Media sound and routing are put back. Needs the
/// Media channel's device on. About 35 s of quiet tones.
/// </summary>
static class EqCompareCommand
{
    static readonly double[] Frequencies = [40, 80, 150, 300, 600, 1000, 2000, 4000, 8000, 12000];

    public static async Task Run(AudioEndpoints endpoints, string[] args)
    {
        var all = endpoints.GetAll();
        var media = all.FirstOrDefault(e => e.SonarChannel == Channel.Media && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        var headset = all.FirstOrDefault(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        using var sonar = SonarEngine.TryCreate(out var error);
        if (media is null || headset is null || sonar is null)
        {
            Console.WriteLine($"Needs the Media channel's device and the headset on, and Sonar's engine. {error}");
            return;
        }

        var which = args.Skip(1).FirstOrDefault() ?? "all";
        var test = SoundSettings.Flat(Channel.Media);
        if (which is "all" or "peak")
            test.ParametricEQ.Filters[0] = new EqFilter(true, 1000, FilterType.Peaking, 6, 1);
        if (which is "all" or "lowshelf")
            test.ParametricEQ.Filters[1] = new EqFilter(true, 150, FilterType.LowShelf, -6, 0.7071f);
        if (which is "all" or "highshelf")
            test.ParametricEQ.Filters[2] = new EqFilter(true, 8000, FilterType.HighShelf, 4, 0.7071f);
        if (which is "all" or "bass")
            test.BassBoostState = new Effect(true, 6);
        if (which is "voice")
            test.VoiceClarityState = new Effect(true, 6);
        if (which is "treble")
            test.TrebleBoostState = new Effect(true, 6);
        Console.WriteLine($"Test EQ: {which}");
        var flat = SoundSettings.Flat(Channel.Media);

        var original = SoundApo.FromApo(sonar, Channel.Media);
        var originalOutput = sonar.GetOutputDevice(Channel.Media);
        using var enumerator = new MMDeviceEnumerator();
        using var mediaDevice = enumerator.GetDevice(media.Id);
        using var headsetDevice = enumerator.GetDevice(headset.Id);
        try
        {
            sonar.SetOutputDevice(Channel.Media, headset.Id);
            sonar.ApplySound(Channel.Media, flat, force: true);
            var sonarFlat = await Sweep(mediaDevice, headsetDevice);
            sonar.ApplySound(Channel.Media, test, force: true);
            var sonarEq = await Sweep(mediaDevice, headsetDevice);
            sonar.ApplySound(Channel.Media, flat, force: true);

            sonar.SetOutputDevice(Channel.Media, null);
            using var engine = new AudioEngine();
            engine.Apply([new ChannelRoute(Channel.Media, media.Id, headset.Id)]);
            await Task.Delay(300);
            var engineFlat = await Sweep(mediaDevice, headsetDevice);
            engine.SetMix(Channel.Media, new ChannelMix(test));
            var engineEq = await Sweep(mediaDevice, headsetDevice);

            Console.WriteLine($"{"Hz",6} {"expected",9} {"Sonar",8} {"ours",8} {"diff",7}");
            for (var i = 0; i < Frequencies.Length; i++)
            {
                var f = Frequencies[i];
                var expected = test.ParametricEQ.Filters.Concat(test.BoostFilters()).Where(x => x is { Enabled: true })
                    .Sum(x => BiquadCoefficients.For(x.Type, x.Frequency, x.QFactor, x.Gain, 48000).ResponseDb(f, 48000));
                var s = sonarEq[i] - sonarFlat[i];
                var o = engineEq[i] - engineFlat[i];
                Console.WriteLine($"{f,6} {expected,9:+0.0;-0.0} {s,8:+0.0;-0.0} {o,8:+0.0;-0.0} {o - s,7:+0.0;-0.0}");
            }
        }
        finally
        {
            sonar.ApplySound(Channel.Media, original, force: true);
            sonar.SetOutputDevice(Channel.Media, string.IsNullOrEmpty(originalOutput) ? null : originalOutput);
            Console.WriteLine("Sonar's Media sound and routing put back.");
        }
    }

    /// <summary>Plays each test tone into the channel and measures it at the headset, in dB.</summary>
    static async Task<double[]> Sweep(MMDevice channel, MMDevice headset)
    {
        var levels = new double[Frequencies.Length];
        var signal = new SignalGenerator(48000, 2) { Frequency = Frequencies[0], Gain = 0.1 };
        using var player = new WasapiPlayerBuilder().WithDevice(channel).WithSharedMode().Build();
        player.Init(signal.ToWaveProvider());
        player.Play();
        for (var i = 0; i < Frequencies.Length; i++)
        {
            signal.Frequency = Frequencies[i];
            await Task.Delay(250); // let the filters and buffers settle
            levels[i] = await Measure(headset, Frequencies[i]);
        }
        player.Stop();
        return levels;
    }

    static async Task<double> Measure(MMDevice device, double frequency)
    {
        using var recorder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithLoopbackCapture().Build();
        var format = recorder.WaveFormat;
        var samples = new List<float>();
        var buffer = new float[format.SampleRate * format.Channels];
        recorder.DataAvailable += (data, _, _, _) =>
        {
            var n = SampleConverter.ToFloat(data, format, buffer);
            lock (samples)
                for (var i = 0; i < n; i += format.Channels)
                    samples.Add(buffer[i]);
        };
        recorder.StartRecording();
        await Task.Delay(1200);
        recorder.StopRecording();
        float[] x;
        lock (samples)
            x = [.. samples];
        var w = 2 * Math.PI * frequency / format.SampleRate;
        double re = 0, im = 0;
        for (var i = 0; i < x.Length; i++)
        {
            re += x[i] * Math.Cos(w * i);
            im -= x[i] * Math.Sin(w * i);
        }
        return 20 * Math.Log10(Math.Max(2 * Math.Sqrt(re * re + im * im) / Math.Max(x.Length, 1), 1e-9));
    }
}
