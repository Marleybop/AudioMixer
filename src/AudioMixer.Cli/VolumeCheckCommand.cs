using AudioMixer.Core.Audio;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>
/// volume-check — does Windows' own volume and mute on a channel's device (the volume keys, the Volume Mixer) still work
/// when AudioMixer's engine plays that channel? Runs the engine on Media with a quiet tone, then sets the Media device to
/// 50 % and to muted and measures the tone on the headset each time. Everything is put back. About 8 s of a quiet tone.
/// </summary>
static class VolumeCheckCommand
{
    public static async Task Run(AudioEndpoints endpoints)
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
        using var enumerator = new MMDeviceEnumerator();
        using var mediaDevice = enumerator.GetDevice(media.Id);
        using var headsetDevice = enumerator.GetDevice(headset.Id);
        var volume = mediaDevice.AudioEndpointVolume;
        var (wasLevel, wasMuted) = (volume.MasterVolumeLevelScalar, volume.Mute);
        var previous = sonar.GetOutputDevice(Channel.Media);
        try
        {
            sonar.SetOutputDevice(Channel.Media, null);
            using var engine = new AudioEngine();
            engine.Apply([new ChannelRoute(Channel.Media, media.Id, headset.Id)]);
            using var tone = new WasapiPlayerBuilder().WithDevice(mediaDevice).WithSharedMode().Build();
            tone.Init(new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.03 }.ToWaveProvider());
            tone.Play();
            await Task.Delay(500);

            volume.MasterVolumeLevelScalar = 1;
            volume.Mute = false;
            var full = await Measure(headsetDevice);
            volume.MasterVolumeLevelScalar = 0.5f;
            await Task.Delay(200);
            var half = await Measure(headsetDevice);
            volume.Mute = true;
            await Task.Delay(200);
            var muted = await Measure(headsetDevice);
            Console.WriteLine($"Media device at 100 %: {full:0.0} dB");
            Console.WriteLine($"Media device at 50 %:  {half:0.0} dB ({half - full:+0.0;-0.0} dB)");
            Console.WriteLine($"Media device muted:    {muted:0.0} dB ({muted - full:+0.0;-0.0} dB)");
            Console.WriteLine($"Volume {(half - full < -3 ? "carries through" : "is ignored")}; mute {(muted - full < -40 ? "carries through" : "is ignored")}.");
        }
        finally
        {
            volume.MasterVolumeLevelScalar = wasLevel;
            volume.Mute = wasMuted;
            sonar.SetOutputDevice(Channel.Media, string.IsNullOrEmpty(previous) ? null : previous);
            Console.WriteLine("Media device volume, mute and Sonar routing put back.");
        }
    }

    static async Task<double> Measure(MMDevice device)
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
        await Task.Delay(1500);
        recorder.StopRecording();
        float[] x;
        lock (samples)
            x = [.. samples];
        var w = 2 * Math.PI * 440 / format.SampleRate;
        double re = 0, im = 0;
        for (var i = 0; i < x.Length; i++)
        {
            re += x[i] * Math.Cos(w * i);
            im -= x[i] * Math.Sin(w * i);
        }
        return 20 * Math.Log10(Math.Max(2 * Math.Sqrt(re * re + im * im) / Math.Max(x.Length, 1), 1e-9));
    }
}
