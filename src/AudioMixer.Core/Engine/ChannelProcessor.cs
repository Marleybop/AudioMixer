using AudioMixer.Core.Sonar;

namespace AudioMixer.Core.Engine;

/// <summary>
/// What one channel should sound like right now. Immutable: the engine swaps in a new one and the audio thread picks it
/// up at the next block, so nothing is locked on the audio thread.
/// </summary>
/// <param name="Sound">EQ and effects; a private copy (never the object the UI edits). Null = untouched.</param>
/// <param name="Volume">Channel volume, 0…1 linear.</param>
/// <param name="ChatMixGain">This channel's ChatMix gain, 0…1 linear (1 when ChatMix doesn't apply).</param>
public sealed record ChannelMix(SoundSettings? Sound, float Volume = 1, bool Muted = false, float ChatMixGain = 1)
{
    public static readonly ChannelMix Default = new((SoundSettings?)null);
}

/// <summary>
/// Applies one channel's EQ, boosts and gain to interleaved float audio at a fixed sample rate. Runs on the audio thread:
/// no allocation and no locks in <see cref="Process"/>.
/// </summary>
public sealed class ChannelProcessor
{
    const int MaxFilters = ParametricEq.BandCount + 3; // the EQ plus bass, voice and treble boost

    readonly double _sampleRate;
    readonly int _channels;
    readonly Biquad[] _filters;
    readonly SmartVolumeProcessor _smartVolume;
    bool _smartVolumeOn;
    ChannelMix _mix = ChannelMix.Default;
    ChannelMix? _applied;
    float _gain;
    float _targetGain;

    public ChannelProcessor(double sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _filters = Enumerable.Range(0, MaxFilters).Select(_ => new Biquad(channels)).ToArray();
        _smartVolume = new SmartVolumeProcessor(sampleRate, channels);
        _gain = _targetGain = TargetGain(_mix);
    }

    public int Channels => _channels;

    /// <summary>A voice channel (Chat): its EQ runs in the voice chain before it gets here, so only gain is applied.</summary>
    public bool Voice { get; init; }

    /// <summary>Hands over new settings; safe from any thread.</summary>
    public ChannelMix Mix
    {
        get => Volatile.Read(ref _mix);
        set => Volatile.Write(ref _mix, value);
    }

    public void Process(Span<float> interleaved)
    {
        var mix = Volatile.Read(ref _mix);
        if (!ReferenceEquals(mix, _applied))
            Apply(mix);

        foreach (var filter in _filters)
            filter.Process(interleaved, _channels);
        if (_smartVolumeOn)
            _smartVolume.Process(interleaved);

        // Ramp the gain over the block so volume, mute and ChatMix changes don't click.
        var frames = interleaved.Length / _channels;
        if (frames == 0)
            return;
        var start = _gain;
        var step = (_targetGain - start) / frames;
        if (step == 0 && start == 1f)
            return;
        for (var f = 0; f < frames; f++)
        {
            var g = start + step * (f + 1);
            for (var ch = 0; ch < _channels; ch++)
                interleaved[f * _channels + ch] *= g;
        }
        _gain = _targetGain;
    }

    /// <summary>Clears the filters' memory, e.g. after a gap in the audio.</summary>
    public void Reset()
    {
        foreach (var filter in _filters)
            filter.Reset();
    }

    void Apply(ChannelMix mix)
    {
        _applied = mix;
        _targetGain = TargetGain(mix);
        var sound = mix.Sound;
        var active = !Voice && sound is { GlobalEnableState: true } && sound.ParametricEQ.Enabled;
        for (var i = 0; i < ParametricEq.BandCount; i++)
            _filters[i].Coefficients = active ? Coefficients(sound!.ParametricEQ.Filters[i]) : BiquadCoefficients.Identity;
        var boosts = active ? sound!.BoostFilters() : [];
        for (var i = 0; i < 3; i++)
            _filters[ParametricEq.BandCount + i].Coefficients = i < boosts.Count ? Coefficients(boosts[i]) : BiquadCoefficients.Identity;

        var smart = !Voice && sound is { GlobalEnableState: true, SmartVolume.Enabled: true };
        if (smart && !_smartVolumeOn)
            _smartVolume.Reset();
        _smartVolumeOn = smart;
        if (smart)
        {
            _smartVolume.TargetLufs = SmartVolumeProcessor.TargetFor(sound!.SmartVolume.Loudness);
            _smartVolume.Amount = sound.SmartVolume.VolumeLevel;
        }
    }

    BiquadCoefficients Coefficients(EqFilter? f) => f is { Enabled: true }
        ? BiquadCoefficients.For(f.Type, f.Frequency, f.QFactor, f.Gain, _sampleRate)
        : BiquadCoefficients.Identity;

    static float TargetGain(ChannelMix mix)
    {
        if (mix.Muted)
            return 0;
        var boostDb = mix.Sound is { GlobalEnableState: true } s ? Math.Clamp(s.GeneralGain, 0, 12) : 0;
        return Math.Clamp(mix.Volume, 0, 1) * Math.Clamp(mix.ChatMixGain, 0, 1) * MathF.Pow(10, boostDb / 20);
    }
}
