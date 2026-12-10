using AudioMixer.Core.Audio;
using AudioMixer.Core.Engine;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

/// <summary>
/// engine [seconds] [channel…] [--tone] [--spatial] — runs AudioMixer's own engine for a while: turns Sonar's routing off for the
/// given channels (Media if none), captures them and plays them on the headset, printing the engine's numbers every
/// second. With --tone it plays a quiet 440 Hz tone into the first channel so there's something to hear. Sonar's routing
/// is put back however the command ends.
/// </summary>
static class EngineCommand
{
    public static async Task Run(AudioEndpoints endpoints, string[] args)
    {
        var seconds = args.Skip(1).Select(a => int.TryParse(a, out var s) ? s : 0).FirstOrDefault(s => s > 0, 10);
        var channels = args.Skip(1).Select(a => !int.TryParse(a, out _) && Enum.TryParse<Channel>(a, true, out var c) ? c : (Channel?)null)
            .OfType<Channel>().Where(c => c != Channel.Mic).Distinct().ToList();
        if (channels.Count == 0)
            channels.Add(Channel.Media);
        var tone = args.Contains("--tone");
        var spatial = args.Contains("--spatial");

        var all = endpoints.GetAll();
        var headset = all.FirstOrDefault(e => e.IsNovaProWireless && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
        if (headset is null)
        {
            Console.WriteLine("The headset's playback device isn't active.");
            return;
        }
        using var sonar = SonarEngine.TryCreate(out var error);
        if (sonar is null)
        {
            Console.WriteLine(error);
            return;
        }

        var routes = new List<ChannelRoute>();
        foreach (var channel in channels)
        {
            var endpoint = all.FirstOrDefault(e => e.SonarChannel == channel && e.Flow == EndpointFlow.Output && e.State == EndpointState.Active);
            if (endpoint is null)
                Console.WriteLine($"{channel}: its Sonar device isn't active, skipped.");
            else
                routes.Add(new ChannelRoute(channel, endpoint.Id, headset.Id));
        }
        if (routes.Count == 0)
            return;

        var previous = routes.ToDictionary(r => r.Channel, r => sonar.GetOutputDevice(r.Channel));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        WasapiPlayer? player = null;
        try
        {
            foreach (var route in routes)
                sonar.SetOutputDevice(route.Channel, null); // Sonar stops sending it to the headset; we take over
            using var engine = new AudioEngine();
            engine.Faulted += (_, _) => Console.WriteLine("engine: something stopped; re-applying");
            if (spatial)
            {
                var sound = SoundSettings.Flat(Channel.Game);
                sound.VirtualSurroundState = true;
                foreach (var route in routes)
                    engine.SetMix(route.Channel, new ChannelMix(sound));
            }
            foreach (var problem in engine.Apply(routes))
                Console.WriteLine(problem);
            Console.WriteLine($"Playing {string.Join(", ", routes.Select(r => r.Channel))} on {headset.DisplayName} for {seconds} s (Ctrl+C stops).");

            if (tone)
            {
                using var device = new MMDeviceEnumerator().GetDevice(routes[0].CaptureId);
                player = new WasapiPlayerBuilder().WithDevice(device).WithSharedMode().Build();
                var signal = new SignalGenerator(48000, 2) { Frequency = 440, Gain = 0.018 }; // about −35 dBFS
                player.Init(signal.ToWaveProvider());
                player.Play();
            }

            while (!stop.IsCancellationRequested)
            {
                try { await Task.Delay(1000, stop.Token); } catch (OperationCanceledException) { }
                foreach (var s in engine.Stats())
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} {s.Channel,-5} {(s.Playing ? "playing" : "waiting"),-7} " +
                        $"peak {20 * Math.Log10(Math.Max(s.Peak, 1e-6)),6:0.0} dB  ratio {s.Ratio:0.00000}  buffered {s.BufferedFrames,6:0} frames  " +
                        $"underruns {s.Underruns}  overflows {s.Overflows}  resyncs {s.Resyncs}");
                if (engine.Stats().Count < routes.Count)
                    foreach (var problem in engine.Apply(routes))
                        Console.WriteLine(problem);
            }
        }
        finally
        {
            player?.Stop();
            player?.Dispose();
            foreach (var (channel, id) in previous)
                sonar.SetOutputDevice(channel, string.IsNullOrEmpty(id) ? null : id);
            Console.WriteLine("Sonar's routing restored.");
        }
    }
}
