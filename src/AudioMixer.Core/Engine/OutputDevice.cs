using AudioMixer.Core.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Plays a <see cref="MixBus"/> on one physical device in shared mode, event-driven on a "Pro Audio" thread. The bus is
/// mixed at the device's own sample rate, so Windows doesn't resample it again.
/// </summary>
public sealed class OutputDevice : IDisposable
{
    const string MmcssTask = "Pro Audio";
    const int LatencyMs = 10;

    readonly WasapiPlayer _player;
    int _stopped;

    public OutputDevice(MMDevice device)
    {
        DeviceId = device.ID;
        Name = device.FriendlyName;
        WaveFormat mix;
        using (var client = device.CreateAudioClient())
            mix = client.MixFormat;
        DeviceChannels = mix.Channels;
        Bus = new MixBus(mix.SampleRate, maxFramesPerRead: mix.SampleRate / 10);

        _player = new WasapiPlayerBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithEventSync()
            .WithLowLatency(true)
            .WithLatency(LatencyMs)
            .WithMmcssThreadPriority(MmcssTask)
            .Build();
        _player.Init(new BusProvider(Bus, WaveFormat.CreateIeeeFloatWaveFormat(mix.SampleRate, mix.Channels)).ToWaveProvider());
        _player.PlaybackStopped += (_, e) => OnStopped(e.Exception);
    }

    public string DeviceId { get; }

    public string Name { get; }

    public int DeviceChannels { get; }

    public MixBus Bus { get; }

    /// <summary>What the device granted: buffer latency and whether low-latency shared mode is on (or why not).</summary>
    public string Describe() => $"{Name}: {_player.LatencyMilliseconds} ms buffer, " +
        (_player.LowLatencyActive ? "low-latency mode" : $"standard mode ({_player.LowLatencyUnavailableReason ?? "not requested"})");

    public int SampleRate => Bus.SampleRate;

    /// <summary>Raised once if playback stops on its own (device removed, disabled or its format changed).</summary>
    public event EventHandler<Exception?>? Stopped;

    public void Start() => _player.Play();

    void OnStopped(Exception? error)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        if (error is not null)
            Log.Warn($"Playback on {Name} stopped", error);
        Stopped?.Invoke(this, error);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        try { _player.Stop(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        _player.Dispose();
    }

    /// <summary>Feeds the player: mixes the bus in stereo and spreads it over however many channels the device has.</summary>
    sealed class BusProvider(MixBus bus, WaveFormat format) : ISampleProvider
    {
        readonly float[] _stereo = new float[bus.MaxFramesPerRead * 2];

        public WaveFormat WaveFormat { get; } = format;

        public int Read(Span<float> buffer)
        {
            var channels = WaveFormat.Channels;
            var frames = buffer.Length / channels;
            var done = 0;
            while (done < frames)
            {
                var block = Math.Min(frames - done, bus.MaxFramesPerRead);
                var stereo = _stereo.AsSpan(0, block * 2);
                bus.Read(stereo);
                Downmix.FromStereo(stereo, buffer.Slice(done * channels, block * channels), channels);
                done += block;
            }
            return frames * channels;
        }
    }
}
