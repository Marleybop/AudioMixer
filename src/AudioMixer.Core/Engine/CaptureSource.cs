using AudioMixer.Core.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace AudioMixer.Core.Engine;

/// <summary>How to capture an endpoint.</summary>
/// <param name="Loopback">Capture what plays on a playback endpoint (a channel's virtual device) rather than record.</param>
/// <param name="EchoReference">For a mic: open it for calls with Windows' echo cancelling against this playback device.</param>
/// <param name="Voice">For a mic: the voice chain (noise cancelling, gate, EQ, compressor), run on the capture thread.</param>
/// <param name="Spatial">For a playback channel: spatial audio, which needs the channel's surround channels before they're folded down.</param>
public sealed record CaptureOptions(bool Loopback = false, MMDevice? EchoReference = null, VoiceProcessor? Voice = null,
    SpatialRenderer? Spatial = null);

/// <summary>
/// Captures one endpoint and fills a stereo ring at the output's sample rate. For a playback endpoint (a channel's
/// virtual device) it captures what apps play into it (loopback); for a microphone, what it records. Runs on its own
/// capture thread: converts to float, folds surround down to stereo and resamples, then hands the audio over through the
/// lock-free ring.
/// </summary>
public sealed class CaptureSource : IDisposable
{
    const string MmcssTask = "Pro Audio";
    const int CaptureBufferMs = 20;

    readonly WasapiRecorder _recorder;
    readonly WaveFormat _format;
    readonly WdlResampler? _resampler;
    float[] _samples = [];
    float[] _stereo = [];
    float[] _resampled = [];
    float[] _mono = [];
    float[] _surround = [];
    readonly int _resampleChannels;
    readonly VoiceProcessor? _voice;
    readonly SpatialRenderer? _spatial;
    int _stopped;

    public CaptureSource(MMDevice device, int outputSampleRate, CaptureOptions options)
    {
        DeviceId = device.ID;
        OutputSampleRate = outputSampleRate;
        _voice = options.Voice;
        _spatial = options.Spatial;
        var builder = new WasapiRecorderBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithEventSync()
            .WithBufferLength(CaptureBufferMs) // the default 100 ms makes loopback deliver in big, late chunks
            .WithMmcssThreadPriority(MmcssTask);
        if (options.Loopback)
            builder = builder.WithLoopbackCapture();
        if (options.Loopback)
        {
            // Loopback hears through Windows' mute on the device (its volume it does follow), so follow the mute here: the
            // Volume Mixer's mute on a channel then works the same as with Sonar.
            // Its own device object: the caller's is released once this is set up.
            _volumeEnumerator = new MMDeviceEnumerator();
            _volumeDevice = _volumeEnumerator.GetDevice(device.ID);
            _endpointVolume = _volumeDevice.AudioEndpointVolume;
            _endpointMuted = _endpointVolume.Mute;
        }
        if (options.EchoReference is { } reference)
            // Windows' echo cancelling only runs on a mic opened for calls; it takes out what plays on the reference.
            builder = builder.WithCommunicationsMode().WithEchoCancellationReferenceEndpoint(reference);
        _recorder = builder.Build();
        _format = _recorder.WaveFormat;
        if (!SampleConverter.Supports(_format))
            throw new NotSupportedException($"{device.FriendlyName} captures in a format AudioMixer can't read ({_format}).");

        if (_format.SampleRate != outputSampleRate)
        {
            _resampler = new WdlResampler();
            _resampler.SetMode(true, 2, false);
            _resampler.SetFilterParms();
            _resampler.SetFeedMode(true); // input-driven: we push what we captured
            _resampler.SetRates(_format.SampleRate, outputSampleRate);
        }

        // With spatial audio the surround channels are resampled as they are (Steam Audio runs at the output's rate);
        // otherwise they're folded to stereo first, which is cheaper.
        _resampleChannels = _spatial is not null ? _format.Channels : 2;
        Ring = new AudioRing(MixBus.Channels, outputSampleRate, outputSampleRate); // one second
        _recorder.DataAvailable += OnData;
        _recorder.RecordingStopped += (_, e) => OnStopped(e.Exception);
    }

    public string DeviceId { get; }

    public int OutputSampleRate { get; }

    /// <summary>The endpoint's own format (what Windows delivers before conversion).</summary>
    public WaveFormat SourceFormat => _format;

    public AudioRing Ring { get; }

    /// <summary>The capture's own buffer latency, as the device granted it.</summary>
    public string Describe() => $"{_format.SampleRate} Hz {_format.Channels} ch, {_recorder.LatencyMilliseconds} ms buffer" +
        (_resampler is null ? "" : $", resampled to {OutputSampleRate} Hz");

    /// <summary>Raised once if capture stops on its own (device removed, disabled or its format changed).</summary>
    public event EventHandler<Exception?>? Stopped;

    public void Start() => _recorder.StartRecording();

    // The capture callback runs under this lock, and Dispose takes it to mark the source closed: once Dispose returns, no
    // callback is still running or will run, so the native noise-cancelling and spatial objects it used can be freed.
    readonly object _gate = new();
    bool _closed;
    readonly MMDeviceEnumerator? _volumeEnumerator;
    readonly MMDevice? _volumeDevice;
    readonly AudioEndpointVolume? _endpointVolume;
    bool _endpointMuted;
    int _packets;

    void OnData(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        lock (_gate)
        {
            if (!_closed)
                Process(data, flags);
        }
    }

    /// <summary>Packets Windows flagged as following a gap in capture (it couldn't deliver in time).</summary>
    public long Discontinuities => Interlocked.Read(ref _discontinuities);
    long _discontinuities;

    void Process(ReadOnlySpan<byte> data, AudioClientBufferFlags flags)
    {
        // Counted only: no logging on the audio thread (it allocates and writes to disk). The host reads the counter.
        if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
            Interlocked.Increment(ref _discontinuities);
        // Read the device's mute every 10 packets (about every 100 ms); cheap, and needs no notification thread.
        if (_endpointVolume is not null && ++_packets % 10 == 0)
        {
            try { _endpointMuted = _endpointVolume.Mute; }
            catch (System.Runtime.InteropServices.COMException) { }
        }
        var channels = _format.Channels;
        var sampleCount = data.Length / (_format.BitsPerSample / 8);
        var frames = sampleCount / channels;
        if (frames == 0)
            return;
        Grow(ref _samples, sampleCount);
        Grow(ref _stereo, frames * 2);

        var samples = _samples.AsSpan(0, frames * channels);
        if ((flags & AudioClientBufferFlags.Silent) != 0 || _endpointMuted)
            samples.Clear();
        else
            SampleConverter.ToFloat(data, _format, _samples);

        if (_spatial is null)
        {
            Downmix.ToStereo(samples, channels, _stereo);
            Deliver(Resample(_stereo.AsSpan(0, frames * 2), 2));
            return;
        }
        var surround = Resample(samples, channels);
        var outFrames = surround.Length / channels;
        Grow(ref _surround, outFrames * 2);
        var stereo = _surround.AsSpan(0, outFrames * 2);
        if (!_spatial.Render(surround, channels, stereo))
            Downmix.ToStereo(surround, channels, stereo);
        Deliver(stereo);
    }

    /// <summary>Converts to the output's rate (or returns the input when it's already there).</summary>
    Span<float> Resample(Span<float> input, int channels)
    {
        if (_resampler is null)
            return input;
        var frames = input.Length / channels;
        var take = _resampler.ResamplePrepare(frames, channels, out var inBuffer);
        input[..(take * channels)].CopyTo(inBuffer);
        var maxOut = (int)Math.Ceiling(frames * (double)OutputSampleRate / _format.SampleRate) + 16;
        Grow(ref _resampled, maxOut * channels);
        var produced = _resampler.ResampleOut(_resampled, take, maxOut, channels);
        return _resampled.AsSpan(0, produced * channels);
    }

    /// <summary>Runs the voice chain, if any, on the mono mix of the two channels, then hands the audio over.</summary>
    void Deliver(Span<float> stereo)
    {
        if (_voice?.Prepare() == true)
        {
            var frames = stereo.Length / 2;
            Grow(ref _mono, frames);
            var mono = _mono.AsSpan(0, frames);
            for (var f = 0; f < frames; f++)
                mono[f] = 0.5f * (stereo[2 * f] + stereo[2 * f + 1]);
            _voice.Process(mono);
            for (var f = 0; f < frames; f++)
                stereo[2 * f] = stereo[2 * f + 1] = mono[f];
        }
        Ring.Write(stereo);
    }

    static void Grow(ref float[] buffer, int length)
    {
        // Packets are the same size every time, so this only allocates on the first few.
        if (buffer.Length < length)
            buffer = new float[length];
    }

    void OnStopped(Exception? error)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;
        if (error is not null)
            Log.Warn($"Capture from {DeviceId} stopped", error);
        Stopped?.Invoke(this, error);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stopped, 1);
        lock (_gate)
            _closed = true;
        _endpointVolume?.Dispose();
        _volumeDevice?.Dispose();
        _volumeEnumerator?.Dispose();
        try { _recorder.StopRecording(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        _recorder.Dispose();
    }
}
