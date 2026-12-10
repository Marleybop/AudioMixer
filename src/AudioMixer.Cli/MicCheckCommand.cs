using AudioMixer.Core.Audio;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>
/// mic-check — the checks behind moving the mic onto AudioMixer's engine:
/// 1. Does Sonar's virtual mic pass audio through unchanged once Sonar's own mic processing is off? (A quiet 1 kHz tone
///    goes in at the virtual mic's playback side and is measured at its recording side.) Sonar's setting is put back.
/// 2. The headset mic's format, and Windows' echo cancelling: is it available, and does opening the mic for calls make
///    Windows turn other sounds down? (Measured with a quiet 440 Hz tone on the headset.)
/// Plays quiet tones into the virtual mic and the headset for a few seconds.
/// </summary>
static class MicCheckCommand
{
    const float ToneLevel = 0.0316f; // −30 dBFS

    public static async Task Run(AudioEndpoints endpoints)
    {
        var all = endpoints.GetAll();
        var micRender = all.FirstOrDefault(e => e.SonarChannel == Channel.Mic && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        var micCapture = all.FirstOrDefault(e => e.SonarChannel == Channel.Mic && e.Flow == EndpointFlow.Input && e.State == EndpointState.Active);
        var headset = all.FirstOrDefault(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        var headsetMic = all.FirstOrDefault(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Input && e.State == EndpointState.Active);
        using var enumerator = new MMDeviceEnumerator();

        Console.WriteLine("== 1. Sonar's virtual mic");
        using var sonar = SonarEngine.TryCreate(out var error);
        if (micRender is null || micCapture is null || sonar is null)
            Console.WriteLine($"Skipped: virtual mic or Sonar engine not available. {error}");
        else
        {
            var wasOn = sonar.GetBool(Channel.Mic, ApoSetting.CaptureState);
            try
            {
                using var render = enumerator.GetDevice(micRender.Id);
                using var capture = enumerator.GetDevice(micCapture.Id);
                using var tone = Play(render, 1000);
                await Task.Delay(500);
                Console.WriteLine($"Sent: {Level.Db(ToneLevel / MathF.Sqrt(2)):0.0} dB RMS at 1 kHz");
                Console.WriteLine($"Sonar processing {(wasOn ? "on" : "off")} (as it was): {await Measure(capture, 1000, loopback: false):0.0} dB");
                sonar.SetBool(Channel.Mic, ApoSetting.CaptureState, false);
                await Task.Delay(300);
                Console.WriteLine($"Sonar processing off: {await Measure(capture, 1000, loopback: false):0.0} dB  (format {Format(capture, false)})");
            }
            finally
            {
                sonar.SetBool(Channel.Mic, ApoSetting.CaptureState, wasOn);
                Console.WriteLine($"Sonar processing put back to {(sonar.GetBool(Channel.Mic, ApoSetting.CaptureState) ? "on" : "off")}.");
            }
        }

        Console.WriteLine();
        Console.WriteLine("== 2. Headset mic and Windows echo cancelling");
        if (headset is null || headsetMic is null)
        {
            Console.WriteLine("Skipped: headset not active.");
            return;
        }
        using var micDevice = enumerator.GetDevice(headsetMic.Id);
        using var headsetDevice = enumerator.GetDevice(headset.Id);
        Console.WriteLine($"Headset mic format: {Format(micDevice, false)}");
        using var reference = Play(headsetDevice, 440);
        await Task.Delay(500);
        var before = await Measure(headsetDevice, 440, loopback: true);
        Console.WriteLine($"Test tone on the headset: {before:0.0} dB");
        try
        {
            using var calls = new WasapiRecorderBuilder().WithDevice(micDevice).WithSharedMode().WithCommunicationsMode()
                .WithEchoCancellationReferenceEndpoint(headsetDevice).Build();
            calls.StartRecording();
            await Task.Delay(1500);
            Console.WriteLine($"Echo cancelling control: {(calls.AcousticEchoCancellationControl is null ? "not available" : "available")}");
            var during = await Measure(headsetDevice, 440, loopback: true);
            Console.WriteLine($"Tone with the mic open for calls: {during:0.0} dB ({during - before:+0.0;-0.0} dB: " +
                $"{(during - before < -3 ? "Windows turns other sounds down" : "no ducking")})");
            calls.StopRecording();
        }
        catch (Exception e)
        {
            Console.WriteLine($"Opening the mic for calls failed: {e.Message}");
        }
    }

    static WasapiPlayer Play(MMDevice device, double frequency)
    {
        var player = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().Build();
        player.Init(new SignalGenerator(48000, 2) { Frequency = frequency, Gain = ToneLevel }.ToWaveProvider());
        player.Play();
        return player;
    }

    static string Format(MMDevice device, bool loopback)
    {
        using var client = device.CreateAudioClient();
        var f = client.MixFormat;
        return $"{f.SampleRate} Hz, {f.Channels} ch, {f.BitsPerSample}-bit";
    }

    /// <summary>Level of one frequency (Goertzel) over 1.5 s, in dB RMS, on the first channel.</summary>
    static async Task<double> Measure(MMDevice device, double frequency, bool loopback)
    {
        var builder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode();
        if (loopback)
            builder = builder.WithLoopbackCapture();
        using var recorder = builder.Build();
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
        await Task.Delay(1500);
        recorder.StopRecording();
        float[] x;
        lock (samples)
            x = [.. samples.Skip(format.SampleRate / 5)];
        if (x.Length == 0)
            return double.NegativeInfinity;
        var w = 2 * Math.PI * frequency / format.SampleRate;
        double re = 0, im = 0;
        for (var i = 0; i < x.Length; i++)
        {
            re += x[i] * Math.Cos(w * i);
            im -= x[i] * Math.Sin(w * i);
        }
        var amplitude = 2 * Math.Sqrt(re * re + im * im) / x.Length;
        return 20 * Math.Log10(Math.Max(amplitude / Math.Sqrt(2), 1e-9));
    }

    static class Level
    {
        public static double Db(double linear) => 20 * Math.Log10(linear);
    }
}
