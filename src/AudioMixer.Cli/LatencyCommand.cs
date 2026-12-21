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
}
