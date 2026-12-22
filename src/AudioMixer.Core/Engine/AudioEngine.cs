using AudioMixer.Core.Diagnostics;
using AudioMixer.Core.Sonar;
using NAudio.CoreAudioApi;

namespace AudioMixer.Core.Engine;

/// <summary>Where one channel's audio comes from and which device it plays on.</summary>
/// <param name="CaptureId">The channel's virtual playback endpoint (captured by loopback); for the mic, the real microphone.</param>
/// <param name="OutputId">The device it plays on; for the mic, the virtual mic's playback side. Null = nowhere.</param>
public sealed record ChannelRoute(Channel Channel, string CaptureId, string? OutputId)
{
    /// <summary>For the mic: the playback device whose sound echo cancelling takes out (where Chat plays).</summary>
    public string? EchoReferenceId { get; init; }
}

/// <summary>Live numbers for one channel, for the log, the CLI and the level meters.</summary>
public sealed record ChannelStats(Channel Channel, string? OutputName, bool Playing, float Peak, double Ratio,
    double BufferedFrames, long Underruns, long Overflows, long Resyncs)
{
    /// <summary>Times the channel went quiet because its apps stopped (not a fault).</summary>
    public long IdleStops { get; init; }

    /// <summary>Gaps Windows reported in the channel's capture.</summary>
    public long CaptureGaps { get; init; }

    /// <summary>The reader's current safety margin, in frames.</summary>
    public int MarginFrames { get; init; }
}

/// <summary>
/// AudioMixer's own audio engine: captures every channel's virtual device, applies that channel's EQ, effects, volume and
/// ChatMix, mixes the channels that share an output and plays them there. It replaces the routing and processing Sonar's
/// APO did. Call <see cref="Apply"/> with the routes whenever they change; it reuses what it can, so a change to one
/// channel doesn't interrupt the others.
/// </summary>
public sealed class AudioEngine : IAudioEngine
{
    readonly MMDeviceEnumerator _enumerator = new();
    readonly object _lock = new();
    readonly Dictionary<Channel, Slot> _slots = new();
    readonly Dictionary<Channel, ChannelMix> _mixes = new();
    readonly Dictionary<string, OutputDevice> _outputs = new();
    VoiceProcessor? _voice;
    VoiceProcessor? _chatVoice;
    SoundSettings? _voiceSound;
    bool _disposed;

    /// <summary>True if AI noise cancelling is available for the mic (its library and model were found).</summary>
    public bool CanCancelNoise { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, DeepFilterSuppressor.ModelFileName));

    /// <summary>True if spatial audio is available (Steam Audio was found).</summary>
    public bool CanSpatialize { get; } = File.Exists(Path.Combine(AppContext.BaseDirectory, "phonon.dll"));

    /// <summary>Something stopped by itself (a device went away or changed format). Re-apply the routes to recover.</summary>
    public event EventHandler? Faulted;

    /// <summary>Always true: in this process, the engine is there until it's disposed.</summary>
    public bool IsAvailable => true;

    event EventHandler? IAudioEngine.AvailabilityChanged { add { } remove { } }

    /// <summary>Sets up, moves or tears down channels so they match <paramref name="routes"/>. Problems are returned, not thrown.</summary>
    public IReadOnlyList<string> Apply(IEnumerable<ChannelRoute> routes)
    {
        var problems = new List<string>();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var wanted = routes.ToDictionary(r => r.Channel);

            foreach (var channel in _slots.Keys.Where(c => !wanted.TryGetValue(c, out var r) || r != _slots[c].Route).ToList())
                RemoveSlot(channel);

            foreach (var route in wanted.Values.Where(r => !_slots.ContainsKey(r.Channel) && r.OutputId is not null))
            {
                try
                {
                    AddSlot(route);
                }
                catch (Exception e)
                {
                    Log.Warn($"Couldn't start the {route.Channel} channel", e);
                    problems.Add($"Couldn't start the {route.Channel} channel: {e.Message}");
                }
            }

            foreach (var id in _outputs.Keys.Where(id => _slots.Values.All(s => s.Output.DeviceId != id)).ToList())
            {
                _outputs[id].Dispose();
                _outputs.Remove(id);
            }
        }
        return problems;
    }

    /// <summary>Sets a channel's sound, volume, mute and ChatMix; takes effect within one audio block.</summary>
    public void SetMix(Channel channel, ChannelMix mix)
    {
        lock (_lock)
        {
            _mixes[channel] = mix;
            if (channel == Channel.Chat && _chatVoice is not null)
                _chatVoice.Sound = mix.Sound;
            if (!_slots.TryGetValue(channel, out var slot))
                return;
            slot.Input.Processor.Mix = mix;
            if (slot.Spatial is { } spatial)
                spatial.Sound = mix.Sound;
        }
    }

    /// <summary>
    /// Sets the mic's voice chain (noise cancelling, gate, EQ, compressor, echo cancelling); a private copy. Turning echo
    /// cancelling on or off reopens the mic, because Windows only cancels echo on a mic opened for calls.
    /// </summary>
    public void SetVoiceSound(SoundSettings sound)
    {
        lock (_lock)
        {
            var echoChanged = (_voiceSound?.AcousticEchoCancelingState ?? false) != sound.AcousticEchoCancelingState;
            _voiceSound = sound;
            if (_voice is not null)
                _voice.Sound = sound;
            if (echoChanged && _slots.TryGetValue(Channel.Mic, out var mic) && !_disposed)
            {
                RemoveSlot(Channel.Mic);
                try { AddSlot(mic.Route); }
                catch (Exception e) { Log.Warn("Couldn't reopen the mic", e); }
            }
        }
    }

    /// <summary>One line per channel and output on how they were set up (buffers, modes), for diagnosing latency.</summary>
    public IReadOnlyList<string> Describe()
    {
        lock (_lock)
            return [.. _slots.Values.Select(s => $"{s.Route.Channel}: capture {s.Capture.Describe()}, buffered {s.Input.Reader.SmoothedFill * 1000 / s.Output.SampleRate:0.0} ms, margin {s.Input.Reader.MarginFrames * 1000 / s.Output.SampleRate} ms"),
                .. _outputs.Values.Select(o => o.Describe())];
    }

    public IReadOnlyList<ChannelStats> Stats()
    {
        lock (_lock)
            return _slots.Values.Select(s => new ChannelStats(s.Route.Channel, s.Output.Name, s.Input.Reader.IsPlaying,
                s.Input.Peak, s.Input.Reader.Ratio, s.Input.Reader.SmoothedFill, s.Input.Reader.Underruns,
                s.Capture.Ring.Overflows, s.Input.Reader.Resyncs)
            {
                IdleStops = s.Input.Reader.IdleStops,
                CaptureGaps = s.Capture.Discontinuities,
                MarginFrames = s.Input.Reader.MarginFrames,
            }).ToList();
    }

    void AddSlot(ChannelRoute route)
    {
        var output = GetOutput(route.OutputId!);
        using var captureDevice = _enumerator.GetDevice(route.CaptureId);
        MMDevice? echoReference = null;
        SpatialRenderer? spatialRenderer = null;
        CaptureOptions options;
        if (route.Channel == Channel.Mic)
        {
            if (_voiceSound?.AcousticEchoCancelingState == true && route.EchoReferenceId is { } referenceId)
                echoReference = _enumerator.GetDevice(referenceId);
            options = new CaptureOptions(EchoReference: echoReference, Voice: _voice ??= CreateVoice(output.SampleRate, _voiceSound));
        }
        else if (route.Channel != Channel.Chat)
        {
            // Spatial audio renders on the capture thread, at the output's rate, before the stereo fold-down.
            var spatial = SpatialRenderer.TryCreate(output.SampleRate);
            if (spatial is not null)
                spatial.Sound = _mixes.GetValueOrDefault(route.Channel)?.Sound;
            spatialRenderer = spatial;
            options = new CaptureOptions(Loopback: true, Spatial: spatial);
        }
        else
            // Incoming voices get the voice chain too (noise cancelling, gate, EQ, compressor), on the capture thread.
            options = new CaptureOptions(Loopback: true, Voice: _chatVoice ??= CreateVoice(output.SampleRate, _mixes.GetValueOrDefault(Channel.Chat)?.Sound));
        CaptureSource capture;
        try { capture = new CaptureSource(captureDevice, output.SampleRate, options); }
        catch
        {
            echoReference?.Dispose();
            spatialRenderer?.Dispose();
            throw;
        }
        try
        {
            var reader = new DriftReader(capture.Ring, output.SampleRate, output.Bus.MaxFramesPerRead);
            var processor = new ChannelProcessor(output.SampleRate, MixBus.Channels)
            {
                Voice = route.Channel == Channel.Chat,
                Mix = _mixes.GetValueOrDefault(route.Channel, ChannelMix.Default),
            };
            var input = new BusInput(route.Channel.ToString(), reader, processor);
            capture.Stopped += (_, _) => OnFaulted();
            output.Bus.Add(input);
            capture.Start();
            _slots[route.Channel] = new Slot(route, capture, output, input, echoReference, spatialRenderer);
        }
        catch
        {
            capture.Dispose();
            echoReference?.Dispose();
            spatialRenderer?.Dispose();
            throw;
        }
    }

    void RemoveSlot(Channel channel)
    {
        var slot = _slots[channel];
        _slots.Remove(channel);
        slot.Output.Bus.Remove(slot.Input);
        slot.Capture.Dispose();
        slot.EchoReference?.Dispose();
        slot.Spatial?.Dispose();
    }

    OutputDevice GetOutput(string id)
    {
        if (_outputs.TryGetValue(id, out var existing))
            return existing;
        using var device = _enumerator.GetDevice(id);
        var output = new OutputDevice(device);
        output.Stopped += (_, _) => OnFaulted();
        output.Start();
        _outputs[id] = output;
        return output;
    }

    // Raised on the capture or render thread that stopped: tear down from the thread pool, never on that thread.
    void OnFaulted() => ThreadPool.QueueUserWorkItem(_ => TearDownAfterFault());

    void TearDownAfterFault()
    {
        // Drop everything so the next Apply rebuilds it.
        lock (_lock)
        {
            if (_disposed)
                return;
            foreach (var channel in _slots.Keys.ToList())
                RemoveSlot(channel);
            foreach (var output in _outputs.Values)
                output.Dispose();
            _outputs.Clear();
        }
        Faulted?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            foreach (var channel in _slots.Keys.ToList())
                RemoveSlot(channel);
            foreach (var output in _outputs.Values)
                output.Dispose();
            _outputs.Clear();
            _voice?.Dispose();
            _voice = null;
            _chatVoice?.Dispose();
            _chatVoice = null;
        }
        _enumerator.Dispose();
    }

    /// <summary>A voice chain with its own noise-cancelling model (it keeps state, so the mic and Chat can't share one).</summary>
    static VoiceProcessor CreateVoice(int sampleRate, SoundSettings? sound)
    {
        var suppressor = DeepFilterSuppressor.TryCreate();
        if (suppressor is not null && suppressor.SampleRate != sampleRate)
        {
            Log.Warn($"Noise cancelling needs {suppressor.SampleRate} Hz; this device runs at {sampleRate} Hz");
            suppressor.Dispose();
            suppressor = null;
        }
        return new VoiceProcessor(sampleRate, suppressor) { Sound = sound };
    }

    sealed record Slot(ChannelRoute Route, CaptureSource Capture, OutputDevice Output, BusInput Input, MMDevice? EchoReference,
        SpatialRenderer? Spatial);
}
