using AudioMixer.Core.Engine;
using NAudio.CoreAudioApi;
using NAudio.Wave;

/// <summary>
/// cable-check &lt;playback device&gt; [recording device] [seconds] — checks that audio played into one device comes out
/// of another intact: a virtual cable, or with no recording device the playback device's own loopback. Devices are
/// matched by part of their name. Three checks, all at −20 dBFS:
/// 1. Channel map: a tone on each playback channel in turn must come back on the same channel.
/// 2. Continuity: a steady tone for the given seconds (default 5) must arrive at unity with no gaps.
/// 3. Latency: clicks timed from the playback device's loopback to where they arrive.
/// 4. For a cable (a recording device given): it works when playback starts first, and is silent once playback stops.
/// With --volume=N the playback device's Windows volume is set to N % for the run (and put back), and the continuity
/// check expects the level to drop by that volume's dB.
/// </summary>
static class CableCheckCommand
{
    const float Level = 0.1f; // −20 dBFS
    const double Frequency = 1000;
    static bool Debug;

    public static async Task Run(string[] args)
    {
        Debug = args.Contains("--debug");
        var volumeArg = args.FirstOrDefault(a => a.StartsWith("--volume="));
        var names = args.Skip(1).Where(a => !int.TryParse(a, out _) && !a.StartsWith("--")).ToList();
        var seconds = args.Skip(1).Select(a => int.TryParse(a, out var s) ? s : 0).FirstOrDefault(s => s > 0, 5);
        if (names.Count == 0)
        {
            Console.WriteLine("Usage: cable-check <playback device> [recording device] [seconds]");
            return;
        }
        using var enumerator = new MMDeviceEnumerator();
        var player = Find(enumerator, DataFlow.Render, names[0]);
        var recorder = names.Count > 1 ? Find(enumerator, DataFlow.Capture, names[1]) : null;
        if (player is null || (names.Count > 1 && recorder is null))
            return;
        var loopback = recorder is null;
        recorder ??= player;
        Console.WriteLine($"Playing into:   {player.FriendlyName} ({Describe(player)})");
        Console.WriteLine($"Recording from: {recorder.FriendlyName} ({(loopback ? "loopback" : Describe(recorder))})");

        var volume = player.AudioEndpointVolume;
        var (wasLevel, wasMuted) = (volume.MasterVolumeLevelScalar, volume.Mute);
        try
        {
            volume.Mute = false;
            volume.MasterVolumeLevelScalar = volumeArg is null ? 1f : int.Parse(volumeArg["--volume=".Length..]) / 100f;
            var expected = -20 + volume.MasterVolumeLevel; // dB below full scale the tone should arrive at
            Console.WriteLine($"Playback device volume: {volume.MasterVolumeLevelScalar * 100:0} % ({volume.MasterVolumeLevel:0.0} dB)");
            // With a volume set, only the level matters: the channel map and latency are the same at any volume.
            var ok = volumeArg is not null || await ChannelMap(player, recorder, loopback);
            ok &= await Continuity(player, recorder, loopback, seconds, expected);
            if (!loopback)
                ok &= await StartStop(player, recorder, expected);
            if (volumeArg is null)
                ok &= await Latency(player, recorder, loopback);
            Console.WriteLine(ok ? "PASS" : "FAIL");
        }
        finally
        {
            volume.MasterVolumeLevelScalar = wasLevel;
            volume.Mute = wasMuted;
        }
    }

    static MMDevice? Find(MMDeviceEnumerator enumerator, DataFlow flow, string name)
    {
        var matches = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active)
            .Where(d => d.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
            return matches[0];
        Console.WriteLine(matches.Count == 0
            ? $"No active {(flow == DataFlow.Render ? "playback" : "recording")} device matches \"{name}\"."
            : $"\"{name}\" matches {matches.Count} devices: {string.Join(", ", matches.Select(m => m.FriendlyName))}");
        return null;
    }

    static WaveFormat MixFormat(MMDevice device)
    {
        using var client = device.CreateAudioClient();
        return client.MixFormat;
    }

    static string Describe(MMDevice device)
    {
        var f = MixFormat(device);
        return $"{f.SampleRate} Hz, {f.Channels} ch";
    }

    /// <summary>Plays the tone on one channel at a time; each must come back loudest on the same channel.</summary>
    static async Task<bool> ChannelMap(MMDevice player, MMDevice recorder, bool loopback)
    {
        var channels = MixFormat(player).Channels;
        var ok = true;
        for (var channel = 0; channel < channels; channel++)
        {
            var levels = await PlayAndMeasure(player, recorder, loopback, channel, TimeSpan.FromMilliseconds(600));
            var loudest = Array.IndexOf(levels, levels.Max());
            var expected = Math.Min(channel, levels.Length - 1);
            var good = loudest == expected && levels[loudest] > -26;
            ok &= good;
            Console.WriteLine($"  channel {channel + 1} → loudest on {loudest + 1} at {levels[loudest]:0.0} dB " +
                $"(others ≤ {levels.Where((_, i) => i != loudest).DefaultIfEmpty(-200).Max():0.0} dB) {(good ? "ok" : "WRONG")}");
        }
        return ok;
    }

    /// <summary>A steady tone on every channel: level at unity and no gaps (10 ms blocks far below the tone).</summary>
    /// <summary>
    /// For a cable: it must work when playback starts before recording (the other checks start recording first), and the
    /// recording must be silent once playback stops.
    /// </summary>
    static async Task<bool> StartStop(MMDevice player, MMDevice recorder, double expected)
    {
        double whilePlaying;
        using (var tone = new WasapiPlayerBuilder().WithDevice(player).WithSharedMode().Build())
        {
            var format = MixFormat(player);
            tone.Init(new Tone(format.SampleRate, format.Channels, null));
            tone.Play();
            await Task.Delay(500);
            whilePlaying = (await Record(recorder, 1000)).Tone;
            tone.Stop();
        }
        await Task.Delay(300);
        var afterStop = (await Record(recorder, 600)).Peak;
        var good = Math.Abs(whilePlaying - expected) < 1 && afterStop == 0;
        Console.WriteLine($"  playback started first: {whilePlaying:0.0} dB; after it stopped: peak {afterStop:0.000000} {(good ? "ok" : "BAD")}");
        return good;
    }

    /// <summary>Records for a while on its own: the tone's level (dBFS) on the first channel and the raw peak.</summary>
    static async Task<(double Tone, float Peak)> Record(MMDevice recorder, int milliseconds)
    {
        using var capture = new WasapiRecorderBuilder().WithDevice(recorder).WithSharedMode().Build();
        var format = capture.WaveFormat;
        var first = new List<float>();
        var peak = 0f;
        var buffer = new float[format.SampleRate * format.Channels];
        capture.DataAvailable += (data, _, _, _) =>
        {
            var n = SampleConverter.ToFloat(data, format, buffer);
            lock (first)
                for (var i = 0; i < n; i++)
                {
                    peak = Math.Max(peak, Math.Abs(buffer[i]));
                    if (i % format.Channels == 0)
                        first.Add(buffer[i]);
                }
        };
        capture.StartRecording();
        await Task.Delay(milliseconds);
        capture.StopRecording();
        lock (first)
        {
            var size = Math.Min(format.SampleRate / 5, first.Count / 2);
            return (size <= 0 ? -200 : Goertzel(first, first.Count / 2 - size / 2, size, format.SampleRate), peak);
        }
    }

    static async Task<bool> Continuity(MMDevice player, MMDevice recorder, bool loopback, int seconds, double expected)
    {
        var blocks = new List<double>();
        await PlayAndRecord(player, recorder, loopback, null, TimeSpan.FromSeconds(seconds), (samples, rate) =>
        {
            var size = rate / 100;
            for (var i = 0; i + size <= samples.Count; i += size)
                blocks.Add(Goertzel(samples, i, size, rate));
        });
        var settled = blocks.Skip(50).SkipLast(10).ToList(); // skip start-up and the tail
        var floor = expected - 20; // a gap: 10 ms far below the tone
        if (settled.Count == 0)
        {
            Console.WriteLine("  continuity: nothing recorded");
            return false;
        }
        var gaps = settled.Count(b => b < floor);
        var median = settled.OrderBy(b => b).ElementAt(settled.Count / 2);
        var good = gaps == 0 && Math.Abs(median - expected) < 1;
        Console.WriteLine($"  continuity over {settled.Count / 100.0:0.0} s: level {median:0.0} dB (expected {expected:0.0}), {gaps} gaps {(good ? "ok" : "BAD")}");
        return good;
    }

    static async Task<bool> Latency(MMDevice player, MMDevice recorder, bool loopback)
    {
        using var atSource = new ClickWatch(player);
        using var atArrival = new SignalRecorder(recorder, loopback);
        await Task.Delay(300);
        using (var clicks = new WasapiPlayerBuilder().WithDevice(player).WithSharedMode().Build())
        {
            clicks.Init(new ClickTrain(48000).ToWaveProvider());
            clicks.Play();
            await Task.Delay(3000);
            clicks.Stop();
        }
        await Task.Delay(300);
        var sent = atSource.Clicks();
        var delays = sent.Select(t => atArrival.FindClick(t - 0.01, t + 0.25) is { } a ? (a - t) * 1000 : double.NaN)
            .Where(d => !double.IsNaN(d)).OrderBy(d => d).ToList();
        if (delays.Count == 0)
        {
            Console.WriteLine($"  latency: no clicks found ({sent.Count} sent)");
            return false;
        }
        Console.WriteLine($"  latency: median {delays[delays.Count / 2]:0.0} ms, min {delays[0]:0.0}, max {delays[^1]:0.0} " +
            $"({delays.Count} of {sent.Count} clicks)");
        return delays.Count >= sent.Count * 0.9;
    }

    /// <summary>The tone's level (dBFS) on each recorded channel, from the middle of the recording.</summary>
    static async Task<double[]> PlayAndMeasure(MMDevice player, MMDevice recorder, bool loopback, int? channel, TimeSpan length)
    {
        double[] levels = [];
        await PlayAndRecord(player, recorder, loopback, channel, length, null, (perChannel, rate) =>
        {
            levels = perChannel.Select(s =>
            {
                var middle = s.Count / 2;
                var size = Math.Min(rate / 5, s.Count / 2);
                return size <= 0 ? -200 : Goertzel(s, middle - size / 2, size, rate);
            }).ToArray();
        });
        return levels;
    }

    static Task PlayAndRecord(MMDevice player, MMDevice recorder, bool loopback, int? channel, TimeSpan length,
        Action<List<float>, int> firstChannel) =>
        PlayAndRecord(player, recorder, loopback, channel, length, firstChannel, null);

    /// <summary>Records while a tone plays (on one channel, or all), then hands over what was recorded.</summary>
    static async Task PlayAndRecord(MMDevice player, MMDevice recorder, bool loopback, int? channel, TimeSpan length,
        Action<List<float>, int>? firstChannel, Action<List<float>[], int>? allChannels)
    {
        var builder = new WasapiRecorderBuilder().WithDevice(recorder).WithSharedMode();
        using var capture = (loopback ? builder.WithLoopbackCapture() : builder).Build();
        var format = capture.WaveFormat;
        var perChannel = Enumerable.Range(0, format.Channels).Select(_ => new List<float>()).ToArray();
        var buffer = new float[format.SampleRate * format.Channels];
        var recording = false;
        int packets = 0, silentPackets = 0;
        capture.DataAvailable += (data, flags, _, _) =>
        {
            if (!Volatile.Read(ref recording))
                return;
            packets++;
            if ((flags & AudioClientBufferFlags.Silent) != 0)
                silentPackets++;
            var n = SampleConverter.ToFloat(data, format, buffer);
            lock (perChannel)
                for (var i = 0; i < n; i++)
                    perChannel[i % format.Channels].Add(buffer[i]);
        };
        capture.StartRecording();

        var playFormat = MixFormat(player);
        using var tone = new WasapiPlayerBuilder().WithDevice(player).WithSharedMode().Build();
        tone.Init(new Tone(playFormat.SampleRate, playFormat.Channels, channel));
        tone.Play();
        await Task.Delay(150); // let playback start before recording
        Volatile.Write(ref recording, true);
        await Task.Delay(length);
        Volatile.Write(ref recording, false);
        if (Debug)
            lock (perChannel) Console.WriteLine($"    debug: {perChannel[0].Count} samples per channel, raw peak {perChannel.SelectMany(l => l).Select(Math.Abs).DefaultIfEmpty(0).Max():0.0000}, format {format}, {packets} packets ({silentPackets} flagged silent), playback state {tone.PlaybackState}, " +
                $"mixer peak on the playback device {player.AudioMeterInformation.MasterPeakValue:0.000}, " +
                $"its volume {player.AudioEndpointVolume.MasterVolumeLevelScalar * 100:0} %{(player.AudioEndpointVolume.Mute ? " MUTED" : "")}, " +
                $"recording volume {recorder.AudioEndpointVolume.MasterVolumeLevelScalar * 100:0} %{(recorder.AudioEndpointVolume.Mute ? " MUTED" : "")}");
        tone.Stop();
        capture.StopRecording();
        lock (perChannel)
        {
            firstChannel?.Invoke(perChannel[0], format.SampleRate);
            allChannels?.Invoke(perChannel, format.SampleRate);
        }
    }

    /// <summary>Level of the test tone in dBFS (peak amplitude), by a single-bin DFT.</summary>
    static double Goertzel(List<float> x, int start, int length, int rate)
    {
        double re = 0, im = 0;
        var w = 2 * Math.PI * Frequency / rate;
        for (var i = 0; i < length; i++)
        {
            re += x[start + i] * Math.Cos(w * i);
            im -= x[start + i] * Math.Sin(w * i);
        }
        return 20 * Math.Log10(Math.Max(2 * Math.Sqrt(re * re + im * im) / length, 1e-10));
    }

    /// <summary>The 1 kHz test tone at −20 dBFS on one channel, or all.</summary>
    /// <remarks>Produces float bytes itself: more than two channels needs the extensible format (with a speaker mask), which
    /// Windows requires and NAudio's float-to-bytes adapter refuses.</remarks>
    sealed class Tone(int rate, int channels, int? only) : IWaveProvider
    {
        long _frame;
        public WaveFormat WaveFormat { get; } = channels > 2 ? new WaveFormatExtensible(rate, 32, channels) : WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);

        public int Read(Span<byte> bytes)
        {
            var buffer = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes[..(bytes.Length / (4 * channels) * 4 * channels)]);
            for (var i = 0; i < buffer.Length; i += channels, _frame++)
            {
                var v = Level * MathF.Sin((float)(2 * Math.PI * Frequency * (_frame % rate) / rate));
                for (var c = 0; c < channels; c++)
                    buffer[i + c] = only is null || only == c ? v : 0;
            }
            return buffer.Length * 4;
        }
    }
}
