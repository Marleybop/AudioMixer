using NAudio.CoreAudioApi;
using NAudio.Wave;

/// <summary>
/// meter [name] [seconds] — prints the peak level of what a playback device is playing (loopback), once a second.
/// The device is the first active output whose name contains <c>name</c> (default: the Arctis headset).
/// </summary>
static class MeterCommand
{
    public static async Task Run(string[] args)
    {
        var name = args.Skip(1).FirstOrDefault(a => !int.TryParse(a, out _)) ?? "Arctis Nova Pro Wireless";
        var seconds = args.Skip(1).Select(a => int.TryParse(a, out var s) ? s : 0).FirstOrDefault(s => s > 0, 5);
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .FirstOrDefault(d => d.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (device is null)
        {
            Console.WriteLine($"No active playback device matches \"{name}\".");
            return;
        }
        using var recorder = new WasapiRecorderBuilder().WithDevice(device).WithSharedMode().WithLoopbackCapture().Build();
        var format = recorder.WaveFormat;
        float peak = 0;
        var gate = new object();
        var samples = new float[format.SampleRate * format.Channels];
        recorder.DataAvailable += (data, _, _, _) =>
        {
            var n = AudioMixer.Core.Engine.SampleConverter.ToFloat(data, format, samples);
            var p = 0f;
            for (var i = 0; i < n; i++)
                p = Math.Max(p, Math.Abs(samples[i]));
            lock (gate)
                peak = Math.Max(peak, p);
        };
        recorder.StartRecording();
        Console.WriteLine($"{device.FriendlyName} ({format.SampleRate} Hz, {format.Channels} ch)");
        for (var i = 0; i < seconds; i++)
        {
            await Task.Delay(1000);
            float p;
            lock (gate)
            {
                p = peak;
                peak = 0;
            }
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} peak {20 * Math.Log10(Math.Max(p, 1e-7)),6:0.0} dBFS");
        }
        recorder.StopRecording();
    }
}
