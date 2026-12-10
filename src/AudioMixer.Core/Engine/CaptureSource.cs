using AudioMixer.Core.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace AudioMixer.Core.Engine;

/// <summary>
/// Captures one endpoint and fills a stereo ring at the output's sample rate. For a playback endpoint (a channel's
/// virtual device) it captures what apps play into it (loopback); for a microphone, what it records. Runs on its own
/// capture thread: converts to float, folds surround down to stereo and resamples, then hands the audio over through the
/// lock-free ring.
/// </summary>
public sealed class CaptureSource : IDisposable
{
    const string MmcssTask = "Pro Audio";

    readonly WasapiRecorder _recorder;
    readonly WaveFormat _format;
    readonly WdlResampler? _resampler;
    float[] _samples = [];
    float[] _stereo = [];
    float[] _resampled = [];
    int _stopped;

    public CaptureSource(MMDevice device, bool loopback, int outputSampleRate)
    {
        DeviceId = device.ID;
        OutputSampleRate = outputSampleRate;
        var builder = new WasapiRecorderBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithEventSync()
            .WithMmcssThreadPriority(MmcssTask);
        if (loopback)
            builder = builder.WithLoopbackCapture();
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

        Ring = new AudioRing(MixBus.Channels, outputSampleRate); // one second
        _recorder.DataAvailable += OnData;
        _recorder.RecordingStopped += (_, e) => OnStopped(e.Exception);
    }

    public string DeviceId { get; }

    public int OutputSampleRate { get; }

    /// <summary>The endpoint's own format (what Windows delivers before conversion).</summary>
    public WaveFormat SourceFormat => _format;

    public AudioRing Ring { get; }

    /// <summary>Raised once if capture stops on its own (device removed, disabled or its format changed).</summary>
    public event EventHandler<Exception?>? Stopped;

    public void Start() => _recorder.StartRecording();

    void OnData(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        var channels = _format.Channels;
        var sampleCount = data.Length / (_format.BitsPerSample / 8);
        var frames = sampleCount / channels;
        if (frames == 0)
            return;
        Grow(ref _samples, sampleCount);
        Grow(ref _stereo, frames * 2);

        if ((flags & AudioClientBufferFlags.Silent) != 0)
            Array.Clear(_stereo, 0, frames * 2);
        else
        {
            SampleConverter.ToFloat(data, _format, _samples);
            Downmix.ToStereo(_samples.AsSpan(0, frames * channels), channels, _stereo);
        }

        if (_resampler is null)
        {
            Ring.Write(_stereo.AsSpan(0, frames * 2));
            return;
        }
        var input = _resampler.ResamplePrepare(frames, 2, out var inBuffer);
        _stereo.AsSpan(0, input * 2).CopyTo(inBuffer);
        var maxOut = (int)Math.Ceiling(frames * (double)OutputSampleRate / _format.SampleRate) + 16;
        Grow(ref _resampled, maxOut * 2);
        var produced = _resampler.ResampleOut(_resampled, input, maxOut, 2);
        Ring.Write(_resampled.AsSpan(0, produced * 2));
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
        try { _recorder.StopRecording(); }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        _recorder.Dispose();
    }
}
