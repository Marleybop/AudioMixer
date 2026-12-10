using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>Removes background noise from voice, frame by frame (AI noise cancelling). Optional: see <see cref="VoiceProcessor"/>.</summary>
public interface INoiseSuppressor : IDisposable
{
    /// <summary>The sample rate it works at.</summary>
    int SampleRate { get; }

    /// <summary>Samples per frame (mono).</summary>
    int FrameSize { get; }

    /// <summary>Delay it adds, in samples.</summary>
    int LatencySamples { get; }

    /// <summary>How hard to clean, 0…1.</summary>
    void SetStrength(float amount);

    /// <summary>Cleans one mono frame of exactly <see cref="FrameSize"/> samples in place.</summary>
    void ProcessFrame(Span<float> frame);
}

/// <summary>
/// The voice chain for the mic (and later Chat): AI noise cancelling, noise gate, EQ and compressor, in that order, then
/// the safety limiter. Works on mono at a fixed sample rate. Settings come from Sonar's voice settings
/// (<see cref="SoundSettings"/>), swapped in as snapshots like <see cref="ChannelProcessor"/>.
/// </summary>
public sealed class VoiceProcessor : IDisposable
{
    readonly double _sampleRate;
    readonly NoiseGate _gate;
    readonly Compressor _compressor;
    readonly Biquad[] _eq;
    readonly INoiseSuppressor? _suppressor;
    readonly float[] _frame;
    int _framed;
    SoundSettings? _sound;
    SoundSettings? _applied;
    bool _gateOn, _compressorOn, _suppressorOn, _active;
    bool _working; // on, and at least one effect changes the sound

    /// <param name="suppressor">AI noise cancelling, if available (its sample rate must match).</param>
    public VoiceProcessor(double sampleRate, INoiseSuppressor? suppressor = null)
    {
        if (suppressor is not null && suppressor.SampleRate != (int)sampleRate)
            throw new ArgumentException($"Noise cancelling runs at {suppressor.SampleRate} Hz, the voice chain at {sampleRate} Hz.");
        _sampleRate = sampleRate;
        _gate = new NoiseGate(sampleRate);
        _compressor = new Compressor(sampleRate);
        _eq = Enumerable.Range(0, ParametricEq.BandCount).Select(_ => new Biquad(1)).ToArray();
        _suppressor = suppressor;
        _frame = new float[suppressor?.FrameSize ?? 1];
    }

    /// <summary>True if AI noise cancelling is available (its library loaded).</summary>
    public bool CanCancelNoise => _suppressor is not null;

    /// <summary>Extra delay from noise cancelling while it's on, in samples.</summary>
    public int LatencySamples => _suppressorOn && _suppressor is not null ? _suppressor.LatencySamples + _suppressor.FrameSize : 0;

    /// <summary>The voice settings; a private copy. Safe from any thread.</summary>
    public SoundSettings? Sound
    {
        get => Volatile.Read(ref _sound);
        set => Volatile.Write(ref _sound, value);
    }

    public NoiseGate Gate => _gate;

    public Compressor Compressor => _compressor;

    /// <summary>Processes mono samples in place. Call from one thread.</summary>
    /// <summary>
    /// Takes up any new settings and says whether the chain will change the sound at all. When it won't, the caller can
    /// skip folding to mono (so a Chat channel with its voice effects off keeps its stereo).
    /// </summary>
    public bool Prepare()
    {
        var sound = Volatile.Read(ref _sound);
        if (!ReferenceEquals(sound, _applied))
            Apply(sound);
        return _working;
    }

    public void Process(Span<float> mono)
    {
        var sound = Volatile.Read(ref _sound);
        if (!ReferenceEquals(sound, _applied))
            Apply(sound);
        if (!_working)
            return;

        // A broken device can deliver NaN or infinity; one of those would poison every filter after it.
        foreach (ref var sample in mono)
            if (!float.IsFinite(sample))
                sample = 0;

        if (_suppressorOn)
            Suppress(mono);
        if (_gateOn)
            _gate.Process(mono, 1);
        foreach (var band in _eq)
            band.Process(mono, 1);
        if (_compressorOn)
            _compressor.Process(mono, 1);
        Limiter.Process(mono);
    }

    /// <summary>
    /// Runs noise cancelling in fixed frames. Output lags input by one frame: each call hands back the frames finished so
    /// far, so the delay is constant rather than depending on how the capture packets fall. The slider sets how hard
    /// the model cleans; it isn't a dry/wet blend, which would smear because the model adds delay.
    /// </summary>
    void Suppress(Span<float> mono)
    {
        var frameSize = _frame.Length;
        for (var i = 0; i < mono.Length; i++)
        {
            var input = mono[i];
            mono[i] = _frame[_framed];
            _frame[_framed] = input;
            if (++_framed < frameSize)
                continue;
            _framed = 0;
            _suppressor!.ProcessFrame(_frame);
        }
    }

    void Apply(SoundSettings? sound)
    {
        _applied = sound;
        _active = sound is { GlobalEnableState: true };
        if (!_active)
        {
            _working = false;
            return;
        }
        var s = sound!;
        // ClearCast, or else the classic background noise reduction, which the same model does more gently.
        var clearCast = s.NoiseCancelingState.Enabled;
        _suppressorOn = _suppressor is not null && (clearCast || s.NoiseReductionState.Enabled);
        if (_suppressorOn)
            _suppressor!.SetStrength(clearCast ? s.NoiseCancelingState.Value : 0.5f * s.NoiseReductionState.Value);
        _gateOn = s.NoiseGateState.Enabled || s.AutomaticNoiseGateState.Enabled;
        _gate.Automatic = s.AutomaticNoiseGateState.Enabled;
        _gate.ThresholdDb = Math.Clamp(s.NoiseGateState.Value, -60, -10);
        _gate.OffsetDb = Math.Clamp(s.AutomaticNoiseGateState.Value, 1, 20);
        _compressorOn = s.VolumeStabilizerState.Enabled;
        _compressor.Amount = s.VolumeStabilizerState.Value;
        var eqOn = s.ParametricEQ.Enabled;
        for (var i = 0; i < _eq.Length; i++)
        {
            var f = s.ParametricEQ.Filters[i];
            _eq[i].Coefficients = eqOn && f is { Enabled: true }
                ? BiquadCoefficients.For(f.Type, f.Frequency, f.QFactor, f.Gain, _sampleRate)
                : BiquadCoefficients.Identity;
        }
        _working = _suppressorOn || _gateOn || _compressorOn || _eq.Any(b => !b.Coefficients.IsIdentity);
    }

    public void Dispose() => _suppressor?.Dispose();
}
